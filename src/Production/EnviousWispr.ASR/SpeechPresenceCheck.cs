using System.Security.Cryptography;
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

    // What auto-stop counts as somebody speaking: 96 ms at 0.3, above what a mouse click, typing or a knock
    // scores and below the words of public recordings. A cough can still pass (#724).
    private const float VoiceScore = 0.3f;
    private const int VoiceFrames = 3;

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

    /// <summary>Whether a voice is heard in these samples, or null when the model broke and cannot tell.</summary>
    public bool? HearsVoice(ReadOnlySpan<float> samples)
    {
        if (samples.Length < Frame * VoiceFrames)
        {
            return false;
        }

        try
        {
            return Listen(samples, (VoiceScore, VoiceFrames)).HasSpeech;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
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
        var input = new float[Context + Frame];
        var state = new float[StateLength];
        var rate = new long[] { SampleRate };
        using var inputValue = OrtValue.CreateTensorValueFromMemory(input, [1, Context + Frame]);
        using var stateValue = OrtValue.CreateTensorValueFromMemory(state, [2, 1, 128]);
        using var rateValue = OrtValue.CreateTensorValueFromMemory(rate, []);
        using var runOptions = new RunOptions();
        var inputs = new Dictionary<string, OrtValue>
        {
            ["input"] = inputValue,
            ["state"] = stateValue,
            ["sr"] = rateValue,
        };

        var inARow = 0;
        for (var start = 0; start < samples.Length; start += Frame)
        {
            // Each frame is read after the end of the one before it.
            input.AsSpan(Frame, Context).CopyTo(input);
            input.AsSpan(Context, Frame).Clear();
            samples.Slice(start, Math.Min(Frame, samples.Length - start)).CopyTo(input.AsSpan(Context));
            using var result = _session.Run(runOptions, inputs, _session.OutputNames);
            var score = result[0].GetTensorDataAsSpan<float>()[0];
            highest = Math.Max(highest, score);
            // Written so that a score that is not a number counts as speech.
            inARow = score < bar.Score ? 0 : inARow + 1;
            if (inARow >= bar.Frames)
            {
                return true;
            }

            result[1].GetTensorDataAsSpan<float>().CopyTo(state);
        }

        return false;
    }
}

/// <summary>The voice model as auto-stop asks it: loaded on the first question, away from the caller (#724).</summary>
/// <param name="load">Starts loading the model; it gives null when it will not load.</param>
public sealed class VoiceListener(Func<Task<SpeechPresenceCheck?>> load)
{
    private const int NewestSecond = 16_000;

    private Task<SpeechPresenceCheck?>? _loading;
    private bool _unheard;

    /// <summary>
    /// Whether the newest second of the take holds a voice. False while the model is loading, because nobody
    /// is known to have spoken yet; the first answer after that looks at all it is given, so a word said
    /// meanwhile is still heard. Null when it cannot tell, so the caller keeps its own rule.
    /// </summary>
    public bool? HearsVoice(ReadOnlySpan<float> take)
    {
        _loading ??= load();
        if (!_loading.IsCompleted)
        {
            _unheard = true;
            return false;
        }

        var ask = _unheard ? take : take[Math.Max(0, take.Length - NewestSecond)..];
        _unheard = false;
        return _loading.IsCompletedSuccessfully ? _loading.Result?.HearsVoice(ask) : null;
    }
}
