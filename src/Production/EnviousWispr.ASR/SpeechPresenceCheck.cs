using System.Security.Cryptography;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Settings;
using Microsoft.ML.OnnxRuntime;

namespace EnviousWispr.ASR;

/// <param name="HasSpeech">True when speech was heard, and whenever the check cannot tell.</param>
/// <param name="HighestScore">The highest score seen; only meaningful when <paramref name="HasSpeech"/> is false.</param>
/// <param name="Failed">The check broke part way, so the answer is yes without the audio having been judged.</param>
public readonly record struct SpeechPresence(bool HasSpeech, float HighestScore, bool Failed = false);

/// <summary>
/// Answers one question before a speech engine runs: is there any speech in this audio? Speech models
/// invent words over silence and noise. The audio is only read, never cut or changed, and where the
/// answer is unsure it is yes: a lost word is worse than an invented one. Ref: #552.
/// </summary>
public sealed class SpeechPresenceCheck : IDisposable
{
    /// <summary>Where the model sits beside the process that runs the check.</summary>
    public const string RelativeModelPath = @"speech-check\silero_vad.onnx";

    /// <summary>
    /// Silero VAD v6.0 as its authors publish it. CHECKED BEFORE USE: a file with one wrong number inside
    /// still loads, and reads real speech as silence.
    /// </summary>
    public const string ModelSha256 = "597d30b3ec076608d059477bb14cfeffdf951bf5cae370d38f65d33bbfe82004";

    private const int SampleRate = 16_000;
    private const int Frame = 512;
    private const int Context = 64;
    private const int StateLength = 2 * 1 * 128;

    // A score that rounds to 0.10 or more, twice in a row (64 ms): the rule as it was measured.
    private const float SpeechScore = 0.095f;
    private const int FramesInARow = 2;

    private const int ShortestJudged = Frame * FramesInARow;

    // A STRETCH ALREADY QUIET AGAINST ITS DICTATION IS HELD TO A CLEAR VOICE: one frame at 0.5. Room tone and the
    // end of a breath after the last words pass the bar above, and Whisper writes a line over them (#609).
    private const float ClearVoiceScore = 0.5f;

    // WHAT AUTO-STOP COUNTS AS SOMEBODY HAVING SPOKEN: 96 ms at 0.5, on the audio as it is. At 0.3, music, typing
    // or kitchen noise counted as a voice somewhere in a minute, and would end a recording before the person
    // began. A cough can still pass, and a very faint voice may not: then the recording is stopped by hand
    // (#724, #839). That speech GOES ON is asked at the bar for a take above, which a faint voice does pass.
    private const float SpokenScore = 0.5f;
    private const int SpokenFrames = 3;

    // The second look: a copy turned up until its loud frames reach this level, at most this many times.
    private const double LoudFrameTarget = 0.1;
    private const double MaximumGain = 100;

    // A frame this many times louder than the loud frames is a knock, not the voice; the look past it
    // starts this many frames (256 ms) later.
    private const double KnockOverLoud = 4;
    private const int FramesSkippedAfterKnock = 8;

    private readonly InferenceSession _session;

    private SpeechPresenceCheck(InferenceSession session) => _session = session;

    /// <summary>
    /// ONLY A WHISPER PROCESS CHECKS ITS TAKES. Whisper is the engine that types words over silence and
    /// noise (196 of 273 recordings with nobody speaking). Parakeet did on 5 and Cohere on 1 at most, and
    /// the check would cost them words they hear today. Ref: #552.
    /// </summary>
    public static bool AppliesTo(string? engine) =>
        FinalAsrEngineChoices.TryParse(engine, out var kind) && kind == FinalAsrEngine.Whisper;

    /// <summary>The check for a process running this engine, or null where the engine gets none or it will not load.</summary>
    public static SpeechPresenceCheck? TryLoadFor(string? engine, string modelPath) =>
        AppliesTo(engine) ? TryLoad(modelPath) : null;

    /// <summary>Loads the check, or null when the model is missing, is not the known file, or will not load.</summary>
    public static SpeechPresenceCheck? TryLoad(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        try
        {
            // The bytes that were checked are the bytes that are loaded.
            var model = File.ReadAllBytes(modelPath);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(model)), ModelSha256, StringComparison.Ordinal))
            {
                return null;
            }

            using var sessionOptions = CreateSessionOptions();
            var session = new InferenceSession(model, sessionOptions);
            return new SpeechPresenceCheck(session);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    // One thread for a very small model, and it must not wait busily between frames (#548).
    private static SessionOptions CreateSessionOptions()
    {
        var sessionOptions = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return sessionOptions;
    }

    /// <summary>16 kHz mono. Stops at the first speech found.</summary>
    /// <param name="samples">The audio as it would go to the engine.</param>
    /// <param name="clearVoiceOnly">Only a clear voice counts: asked of a stretch that is quiet against its dictation.</param>
    public SpeechPresence Judge(ReadOnlySpan<float> samples, bool clearVoiceOnly = false)
    {
        // Too short to hold two frames: nothing to judge by.
        if (samples.Length < ShortestJudged)
        {
            return new SpeechPresence(HasSpeech: true, HighestScore: 0);
        }

        // A CHECK THAT BREAKS LETS THE TAKE THROUGH. Without this the error ends the speech worker, and the
        // words are lost to a check that exists only to leave them out when there are none.
        try
        {
            return Listen(samples, clearVoiceOnly ? (ClearVoiceScore, 1) : (SpeechScore, FramesInARow));
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return new SpeechPresence(HasSpeech: true, HighestScore: 0, Failed: true);
        }
    }

    public void Dispose() => _session.Dispose();

    private SpeechPresence Listen(ReadOnlySpan<float> samples, (float Score, int Frames) bar)
    {
        var highest = 0f;
        var levels = Measure(samples);
        if (Hears(samples, levels.Loud, bar, ref highest))
        {
            return new SpeechPresence(HasSpeech: true, highest);
        }

        // A KNOCK CAN LEAVE THE MODEL DEAF TO QUIET WORDS RIGHT AFTER IT, so look once more, past it.
        var past = (levels.LoudestFrame + 1 + FramesSkippedAfterKnock) * Frame;
        if (levels.Loud > 0 &&
            levels.Loudest >= KnockOverLoud * levels.Loud &&
            samples.Length - past >= ShortestJudged &&
            Hears(samples[past..], Measure(samples[past..]).Loud, bar, ref highest))
        {
            return new SpeechPresence(HasSpeech: true, highest);
        }

        return new SpeechPresence(HasSpeech: false, highest);
    }

    // As it is, then turned up: a quiet or whispered voice is heard better louder. The copy goes to the
    // model only.
    private bool Hears(ReadOnlySpan<float> samples, double loud, (float Score, int Frames) bar, ref float highest)
    {
        if (Scan(samples, bar, ref highest))
        {
            return true;
        }

        var gain = loud > 0 ? (float)Math.Clamp(LoudFrameTarget / loud, 1, MaximumGain) : 1f;
        if (gain <= 1)
        {
            return false;
        }

        var louder = new float[samples.Length];
        for (var index = 0; index < samples.Length; index++)
        {
            louder[index] = Math.Clamp(samples[index] * gain, -1f, 1f);
        }

        return Scan(louder, bar, ref highest);
    }

    // THE LOUD FRAMES' LEVEL (their 90th percentile), not the loudest sample: one key click before quiet
    // words must not decide how far the words are turned up. Frames of pure digital silence are left out,
    // or a few words in a long silent stretch would count for nothing.
    private static (double Loud, double Loudest, int LoudestFrame) Measure(ReadOnlySpan<float> samples)
    {
        var levels = new double[(samples.Length + Frame - 1) / Frame];
        var loudestFrame = 0;
        for (var frame = 0; frame < levels.Length; frame++)
        {
            var start = frame * Frame;
            var count = Math.Min(Frame, samples.Length - start);
            var sum = 0d;
            foreach (var sample in samples.Slice(start, count))
            {
                sum += (double)sample * sample;
            }

            levels[frame] = Math.Sqrt(sum / count);
            if (levels[frame] > levels[loudestFrame])
            {
                loudestFrame = frame;
            }
        }

        var loudest = levels[loudestFrame];
        Array.Sort(levels);
        var first = Array.FindIndex(levels, level => level > 0);
        var loud = first < 0 ? 0 : levels[first + (int)((levels.Length - 1 - first) * 0.9)];
        return (loud, loudest, loudestFrame);
    }

    private bool Scan(ReadOnlySpan<float> samples, (float Score, int Frames) bar, ref float highest)
    {
        using var ear = new Ear(_session);
        var inARow = 0;
        for (var start = 0; start < samples.Length; start += Frame)
        {
            var score = ear.Score(samples.Slice(start, Math.Min(Frame, samples.Length - start)));
            highest = Math.Max(highest, score);
            // Written so that a score that is not a number counts as speech.
            inARow = score < bar.Score ? 0 : inARow + 1;
            if (inARow >= bar.Frames)
            {
                return true;
            }
        }

        return false;
    }

    // One pass through one stretch of audio: the model carries what it has heard from frame to frame.
    private sealed class Ear : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly float[] _input = new float[Context + Frame];
        private readonly float[] _state = new float[StateLength];
        private readonly OrtValue _inputValue;
        private readonly OrtValue _stateValue;
        private readonly OrtValue _rateValue;
        private readonly RunOptions _runOptions = new();
        private readonly Dictionary<string, OrtValue> _inputs;

        public Ear(InferenceSession session)
        {
            _session = session;
            _inputValue = OrtValue.CreateTensorValueFromMemory(_input, [1, Context + Frame]);
            _stateValue = OrtValue.CreateTensorValueFromMemory(_state, [2, 1, 128]);
            _rateValue = OrtValue.CreateTensorValueFromMemory(new long[] { SampleRate }, []);
            _inputs = new Dictionary<string, OrtValue>
            {
                ["input"] = _inputValue,
                ["state"] = _stateValue,
                ["sr"] = _rateValue,
            };
        }

        /// <summary>The model's score for the next frame, or for the shorter rest of the audio.</summary>
        public float Score(ReadOnlySpan<float> frame)
        {
            // Each frame is read after the end of the one before it.
            _input.AsSpan(Frame, Context).CopyTo(_input);
            _input.AsSpan(Context, Frame).Clear();
            frame.CopyTo(_input.AsSpan(Context));
            using var result = _session.Run(_runOptions, _inputs, _session.OutputNames);
            result[1].GetTensorDataAsSpan<float>().CopyTo(_state);
            return result[0].GetTensorDataAsSpan<float>()[0];
        }

        public void Dispose()
        {
            _runOptions.Dispose();
            _rateValue.Dispose();
            _stateValue.Dispose();
            _inputValue.Dispose();
        }
    }

    /// <summary>One recording heard for auto-stop, a frame at a time as its audio arrives (#839).</summary>
    /// <param name="loading">The model, loading or loaded; it gives null when it will not load.</param>
    internal sealed class LiveTake(Task<SpeechPresenceCheck?> loading) : IVoiceTake
    {
        private readonly float[] _frame = new float[Frame];
        private readonly float[] _turnedUp = new float[Frame];
        // The level of every frame that was not pure digital silence, kept in order.
        private readonly List<double> _levels = [];
        private Ear? _asItIs;
        private Ear? _turned;
        private int _held;
        private long _frames;
        private long _lastVoice;
        private int _spokenRun;
        private int _asItIsRun;
        private int _turnedRun;
        private bool _broken;

        public bool SomebodySpoke { get; private set; }

        public TimeSpan Silence => TimeSpan.FromSeconds((_frames - _lastVoice) * Frame / (double)SampleRate);

        public bool? Hear(ReadOnlySpan<float> samples, CancellationToken cancellationToken)
        {
            if (_broken)
            {
                return null;
            }

            if (!loading.IsCompleted)
            {
                return false;
            }

            if (!loading.IsCompletedSuccessfully || loading.Result is not { } check)
            {
                return null;
            }

            try
            {
                _asItIs ??= new Ear(check._session);
                _turned ??= new Ear(check._session);
                while (!samples.IsEmpty)
                {
                    var take = Math.Min(Frame - _held, samples.Length);
                    samples[..take].CopyTo(_frame.AsSpan(_held));
                    samples = samples[take..];
                    _held += take;
                    if (_held < Frame)
                    {
                        break;
                    }

                    _held = 0;
                    // The recording's end is waiting on this loop, so a long stretch can be left unheard.
                    cancellationToken.ThrowIfCancellationRequested();
                    HearFrame(_asItIs, _turned);
                }

                return true;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
            {
                _broken = true;
                return null;
            }
        }

        // Speech goes on while the audio, as it is or turned up, passes the bar a take is judged by.
        private void HearFrame(Ear asItIs, Ear turned)
        {
            _frames++;
            var score = asItIs.Score(_frame);
            _spokenRun = score >= SpokenScore ? _spokenRun + 1 : 0;
            SomebodySpoke |= _spokenRun >= SpokenFrames;
            // Written so that a score that is not a number counts as speech.
            _asItIsRun = score < SpeechScore ? 0 : _asItIsRun + 1;

            var gain = TurnUp();
            for (var index = 0; index < Frame; index++)
            {
                _turnedUp[index] = Math.Clamp(_frame[index] * gain, -1f, 1f);
            }

            _turnedRun = turned.Score(_turnedUp) < SpeechScore ? 0 : _turnedRun + 1;
            if (_asItIsRun >= FramesInARow || _turnedRun >= FramesInARow)
            {
                _lastVoice = _frames;
            }
        }

        // The same turn-up as the check of a take, from the loud frames heard so far.
        private float TurnUp()
        {
            var sum = 0d;
            foreach (var sample in _frame)
            {
                sum += (double)sample * sample;
            }

            if (sum > 0)
            {
                var level = Math.Sqrt(sum / Frame);
                var at = _levels.BinarySearch(level);
                _levels.Insert(at < 0 ? ~at : at, level);
            }

            return _levels.Count == 0
                ? 1f
                : (float)Math.Clamp(LoudFrameTarget / _levels[(int)((_levels.Count - 1) * 0.9)], 1, MaximumGain);
        }

        public void Dispose()
        {
            _asItIs?.Dispose();
            _turned?.Dispose();
        }
    }
}

/// <summary>The voice model as auto-stop asks it: loaded for the first recording it watches, away from the caller (#724).</summary>
/// <param name="load">Starts loading the model; it gives null when it will not load.</param>
public sealed class VoiceListener(Func<Task<SpeechPresenceCheck?>> load)
{
    private Task<SpeechPresenceCheck?>? _loading;

    /// <summary>Starts hearing one recording. Loading the model starts here and is not waited for.</summary>
    public IVoiceTake StartTake() => new SpeechPresenceCheck.LiveTake(_loading ??= load());
}
