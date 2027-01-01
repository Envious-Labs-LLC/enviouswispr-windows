using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline;

/// <summary>Where a long recording is cut: at the quietest moment near the piece's limit, never mid-word.</summary>
/// <remarks>
/// THE ENGINES TAKE ONE PIECE AT A TIME AND NONE TAKES AN HOUR. Parakeet runs a clip through one encoder pass, so
/// memory grows with its length, and the worker's request has a two-minute deadline. So a file is transcribed in
/// pieces of at most a minute, and each piece ends at the lowest-energy tenth of a second in its last ten seconds -
/// between words, where a cut loses nothing. Ref: #211.
/// </remarks>
public static class AudioPieceCutter
{
    public const int SampleRate = AudioQuietCut.DefaultSampleRate;
    public static readonly int MaximumPieceSamples = SampleRate * AudioQuietCut.MaximumPieceSeconds;
    public static readonly int SearchSamples = SampleRate * AudioQuietCut.SearchWindowSeconds;

    /// <summary>How many samples of <paramref name="audio"/> the next piece takes.</summary>
    /// <param name="audio">The audio not yet transcribed, from its start.</param>
    /// <param name="atEnd">True when nothing follows <paramref name="audio"/>: a short remainder is the last piece.</param>
    public static int NextPieceLength(ReadOnlySpan<float> audio, bool atEnd, int sampleRate = SampleRate) =>
        AudioQuietCut.NextPieceLength(audio, atEnd, sampleRate);

    /// <summary>A piece with nothing in it: Whisper writes words into silence, so it is not sent at all.</summary>
    public static bool IsSilent(ReadOnlySpan<float> piece) => AudioQuietCut.IsSilent(piece);
}

public enum FileTranscriptionOutcome
{
    /// <summary>Every piece was transcribed.</summary>
    Completed,

    /// <summary>The file held no speech, or nothing the engine turned into words.</summary>
    Empty,

    /// <summary>The person stopped it; the words so far are kept.</summary>
    Cancelled,

    /// <summary>A piece failed; the words so far are kept.</summary>
    Failed,

    /// <summary>
    /// Never started: the session was in use - a dictation, an update - and the job holds it for the whole file or
    /// not at all. <see cref="FileTranscriptionResult.Refusal"/> says why.
    /// </summary>
    Refused,
}

/// <summary>How far a job has got, for the page's bar.</summary>
public sealed record FileTranscriptionProgress(
    int PiecesDone,
    TimeSpan AudioDone,
    TimeSpan? AudioTotal,
    bool IsPolishing = false,
    FinalAsrEngine? LoadingModel = null,
    // AudioDone is then how much of the recording the speaker step has heard.
    bool IsFindingSpeakers = false,
    // Counts only, null until known.
    int? WordsSoFar = null,
    int? SpeakersFound = null,
    int? SectionActive = null,
    int? SectionsDone = null,
    int? SectionsTotal = null);

/// <summary>Why a completed file run of two or more voices, or one that could not tell, has no speaker labels.</summary>
public enum SpeakerNotice
{
    None,

    /// <summary>The speaker step could not be run, or heard nobody.</summary>
    Failed,

    /// <summary>The speaker step stopped answering.</summary>
    DidNotFinish,

    /// <summary>Two or more voices, but the speech engine gives no time for each word.</summary>
    NoWordTimes,
}

/// <summary>Maps file transcription lifecycle events onto the honest 3-step progress bar.</summary>
public static class FileTranscriptionStepState
{
    public const int ChooseFileStep = 1;
    public const int TranscribingStep = 2;
    public const int DoneStep = 3;

    public static int StartStep => TranscribingStep;

    public static int StepForProgress(FileTranscriptionProgress? progress) => TranscribingStep;

    public static int StepForOutcome(FileTranscriptionOutcome outcome) =>
        outcome == FileTranscriptionOutcome.Completed ? DoneStep : ChooseFileStep;

    public static int ClampStep(int step) => Math.Clamp(step, ChooseFileStep, DoneStep);

    public static string ClassifyStartRefusal(SessionHoldAttempt? refusal) => refusal switch
    {
        { Refusal: SessionHoldRefusal.Dictation } => "dictation_active",
        { HeldBy: SessionHolder.UpdateApply } => "update_in_progress",
        { HeldBy: SessionHolder.FileTranscription } => "file_transcription_active",
        { HeldBy: SessionHolder.SpeechEngineSwitch } => "engine_updating",
        { HeldBy: SessionHolder.DataDeletion } => "data_deletion",
        { HeldBy: SessionHolder.LastDictationReuse or SessionHolder.SavedDictationPaste } => "pasting",
        _ => "engine_busy",
    };
}

/// <param name="Refusal">For <see cref="FileTranscriptionOutcome.Refused"/>: why the session could not be had.</param>
/// <param name="FailureCategory">Why a run failed, when it is something other than the speech engine.</param>
/// <param name="UnloadableModel">A model chosen for this run that could not be loaded, so nothing was transcribed.</param>
public sealed record FileTranscriptionResult(
    FileTranscriptionOutcome Outcome,
    string Text,
    int Pieces,
    TimeSpan AudioDone,
    AppError? Error = null,
    SessionHoldAttempt? Refusal = null,
    string? EngineId = null,
    string? DetectedLanguage = null,
    string? RawText = null,
    TranscriptTimingSidecar? TimingSidecar = null,
    Guid? SavedHistoryEntryId = null,
    bool HistorySaveAttempted = false,
    string? UnpolishedText = null,
    bool WasPolished = false,
    string? PolishFallbackReason = null,
    string? PolishProviderId = null,
    string? PolishModelId = null,
    bool PolishUsedCloud = false,
    FinalAsrEngine? UnloadableModel = null,
    AppFailureCategory FailureCategory = AppFailureCategory.None,
    // Text is then the turns joined, and UnpolishedText the turns before AI Polish.
    SpeakerLabels? Speakers = null,
    SpeakerNotice SpeakerNotice = SpeakerNotice.None)
{
    public static string UnreadableFileSentence =>
        Loc.T("We cannot open this file. It may be damaged, in use by another program, or a type this PC cannot play.");

    /// <summary>Opening or reading the file is what failed, so the speech engine is not to blame.</summary>
    public bool FileUnreadable => Outcome == FileTranscriptionOutcome.Failed &&
        FailureCategory is AppFailureCategory.InvalidData or AppFailureCategory.StorageUnavailable;

    /// <summary>What the diagnostics log records for how this run ended.</summary>
    public AppFailureCategory LogCategory =>
        Outcome != FileTranscriptionOutcome.Failed ? AppFailureCategory.None
        : FailureCategory == AppFailureCategory.None ? AppFailureCategory.AsrUnavailable
        : FailureCategory;
}

/// <summary>Everything a job touches, handed in so a test drives it without an engine or a file.</summary>
/// <param name="Transcribe">One piece through the final engine.</param>
/// <param name="Finish">The deterministic text pipeline over the joined words, with the person's settings.</param>
/// <param name="Polish">Optional chunked AI Polish post-pass over the deterministic transcript.</param>
/// <param name="Speakers">Who speaks when in the recording; told how much of it has been heard. Ref: #836.</param>
/// <param name="PolishTurns">The AI Polish post-pass for a transcript with speakers, turn by turn.</param>
public sealed record FileTranscriptionEnvironment(
    Func<CapturedAudio, CancellationToken, Task<Transcript>> Transcribe,
    Func<Transcript, CancellationToken, Task<string>> Finish,
    Func<string, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>>? Polish = null,
    Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>>? Speakers = null,
    Func<IReadOnlyList<string>, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>>? PolishTurns = null);

/// <summary>Transcribes a decoded file piece by piece. Ref: #211, macOS #2648.</summary>
/// <remarks>
/// THE CALLER HOLDS THE SESSION FOR THE WHOLE FILE, as macOS does (founder decision 2026-09-04): a press during
/// the job is refused at once and says why, rather than queued - a queued press would open the microphone
/// minutes after the person let go. An earlier version held the engine one piece at a time so a dictation could
/// go first, and a review showed that press was dropped silently instead. A FAILURE OR A CANCEL KEEPS THE WORDS
/// SO FAR, the product's rule that a failure returns the last good text rather than nothing.
/// </remarks>
public static class FileTranscriptionJob
{
    public static async Task<FileTranscriptionResult> RunAsync(
        IAudioSampleSource audio,
        FileTranscriptionEnvironment environment,
        IProgress<FileTranscriptionProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(environment);
        var sessionId = DictationSessionId.Create();
        // ONE FILE IS ONE SESSION: every line its pieces and its clean-up write is joined to it.
        using var scope = DictationScope.Begin(sessionId.Value);
        var words = new StreamingTranscriptAccumulator();
        var timedPieces = new List<TimedTranscriptPiece>();
        Transcript? first = null;
        var language = new DictationLanguage();
        var pieces = 0;
        var samplesDone = 0L;
        var pending = new List<float>(AudioPieceCutter.MaximumPieceSamples * 2);
        var buffer = new float[AudioPieceCutter.SampleRate];
        var atEnd = false;

        TranscriptTimingSidecar? BuildRawSidecar(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText) || timedPieces.Count == 0)
            {
                return null;
            }

            var elapsedMs = (int)Math.Round(Seconds(samplesDone).TotalMilliseconds);
            var audioDurationMs = audio.Duration is { TotalMilliseconds: > 0 } known
                ? Math.Max(elapsedMs, (int)Math.Round(known.TotalMilliseconds))
                : elapsedMs;
            return TranscriptTimingSidecarBuilder.Build(rawText, timedPieces, audioDurationMs);
        }

        FileTranscriptionResult Ended(FileTranscriptionOutcome outcome, AppError? error = null)
        {
            var rawText = words.ToString();
            var sidecar = words.IsEmpty ? null : BuildRawSidecar(rawText);
            return new FileTranscriptionResult(
                outcome,
                rawText,
                pieces,
                Seconds(samplesDone),
                error,
                RawText: words.IsEmpty ? null : rawText,
                TimingSidecar: sidecar);
        }

        try
        {
            while (true)
            {
                while (!atEnd && pending.Count <= AudioPieceCutter.MaximumPieceSamples)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read;
                    try
                    {
                        read = audio.Read(buffer);
                    }
                    catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                    {
                        // The file, not the engine: the page says so when nothing was read before it.
                        return Ended(FileTranscriptionOutcome.Failed) with
                        {
                            FailureCategory = exception is IOException
                                ? AppFailureCategory.StorageUnavailable
                                : AppFailureCategory.InvalidData,
                        };
                    }

                    if (read == 0)
                    {
                        atEnd = true;
                        break;
                    }

                    pending.AddRange(buffer.AsSpan(0, read));
                }

                var length = AudioPieceCutter.NextPieceLength(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending), atEnd);
                if (length == 0)
                {
                    break;
                }

                var pieceStartSamples = samplesDone;
                var piece = pending.GetRange(0, length).ToArray();
                pending.RemoveRange(0, length);
                pieces++;
                if (!AudioPieceCutter.IsSilent(piece))
                {
                    var transcript = await language.ReadAsync(
                        new CapturedAudio(sessionId, piece, AudioPieceCutter.SampleRate, Channels: 1, WantsWordTimes: true),
                        environment.Transcribe,
                        cancellationToken).ConfigureAwait(false);
                    first ??= transcript;
                    if (!string.IsNullOrWhiteSpace(transcript.Text))
                    {
                        var trimmedPieceText = transcript.Text.Trim();
                        words.Append(trimmedPieceText, PieceSeamCasing.ForFile(transcript));
                        // The subtitle times are found by these words, so they are taken as written.
                        trimmedPieceText = words.ToString()[^trimmedPieceText.Length..];
                        var pieceStart = Seconds(pieceStartSamples);
                        var pieceEnd = Seconds(pieceStartSamples + length);
                        var pieceStartMs = (int)Math.Round(pieceStart.TotalMilliseconds);
                        var pieceEndMs = Math.Max(pieceStartMs + 1, (int)Math.Round(pieceEnd.TotalMilliseconds));
                        timedPieces.Add(new TimedTranscriptPiece(
                            trimmedPieceText,
                            pieceStartMs,
                            pieceEndMs,
                            ShiftPieceTokenTimings(transcript.TokenTimings, pieceStart, pieceEnd)));
                    }
                }

                samplesDone += length;
                progress?.Report(new FileTranscriptionProgress(pieces, Seconds(samplesDone), audio.Duration));
            }

            if (words.IsEmpty || first is null)
            {
                return Ended(FileTranscriptionOutcome.Empty);
            }

            var rawJoinedText = words.ToString();
            var joined = language.Stamp(new Transcript(
                sessionId,
                rawJoinedText,
                first.EngineId,
                DetectedLanguage: first.DetectedLanguage,
                RecognitionLanguage: first.RecognitionLanguage));

            // EVERY WORD HAS BEEN READ, so a Stop from here on ends a finished run that says what it lacks: the run is
            // saved like any other, where a cancelled one would leave History without the file. Ref: #732.
            var rawSidecar = BuildRawSidecar(rawJoinedText);
            string finished;
            string? stopped = null;
            IReadOnlyList<SpeakerTurn>? turns = null;
            var speakerNotice = SpeakerNotice.None;
            try
            {
                if (environment.Speakers is { } speakers)
                {
                    var duration = audio.Duration;
                    var piecesRead = pieces;
                    void Report(TimeSpan done) => progress?.Report(
                        new FileTranscriptionProgress(piecesRead, done, duration, IsFindingSpeakers: true));
                    Report(TimeSpan.Zero);
                    var heard = await FindSpeakersAsync(speakers, rawJoinedText, rawSidecar, new Heard(Report), cancellationToken)
                        .ConfigureAwait(false);
                    speakerNotice = heard.Notice;
                    if (heard.Turns is { } raw)
                    {
                        turns = await FinishTurnsAsync(environment, joined, raw, cancellationToken).ConfigureAwait(false);
                    }
                }

                // AFTER THE TURNS: the polish is told what the clean-up read in the last text it was given, and that
                // has to be the whole recording rather than its last turn.
                finished = await environment.Finish(joined, cancellationToken).ConfigureAwait(false);
                if (turns is not null)
                {
                    finished = SpeakerLabels.Join(turns);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                finished = rawJoinedText;
                turns = null;
                stopped = Loc.T("Stopped before the words were cleaned up, so your original transcript was kept.");
            }

            var finalSidecar = rawSidecar is not null
                ? SubtitleExporter.ProjectSidecarToCleanedText(
                    rawSidecar,
                    rawJoinedText,
                    finished,
                    joined.DetectedLanguage ?? joined.RecognitionLanguage)
                : null;

            FileTranscriptionPolishOutcome? polishOutcome = null;
            // With speakers the words are cleaned turn by turn or not at all: cleaned as one text they would lose them.
            var spokenLanguage = joined.DetectedLanguage ?? joined.RecognitionLanguage;
            Func<CancellationToken, Task<FileTranscriptionPolishOutcome>>? polish = turns is not null
                ? environment.PolishTurns is { } byTurn
                    ? token => byTurn([.. turns.Select(turn => turn.Text)], spokenLanguage, token)
                    : null
                : environment.Polish is { } whole ? token => whole(finished, spokenLanguage, token) : null;
            if (stopped is null && polish is not null && !string.IsNullOrWhiteSpace(finished))
            {
                progress?.Report(new FileTranscriptionProgress(pieces, Seconds(samplesDone), audio.Duration, IsPolishing: true));
                try
                {
                    polishOutcome = await polish(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    stopped = Loc.T("AI Polish was stopped, so your original transcript was kept.");
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                {
                    polishOutcome = new FileTranscriptionPolishOutcome(
                        finished,
                        finished,
                        WasPolished: false,
                        FallbackReason: Loc.T("AI Polish could not finish, so your original transcript was kept."));
                }
            }

            var labels = turns is null ? null : Label(turns, polishOutcome?.Turns);
            return new FileTranscriptionResult(
                FileTranscriptionOutcome.Completed,
                labels is not null ? SpeakerLabels.Join(labels.Turns) : polishOutcome?.DisplayText ?? finished,
                pieces,
                Seconds(samplesDone),
                EngineId: joined.EngineId,
                DetectedLanguage: joined.DetectedLanguage,
                RawText: rawJoinedText,
                TimingSidecar: finalSidecar,
                UnpolishedText: finished,
                WasPolished: polishOutcome?.WasPolished ?? false,
                PolishFallbackReason: stopped ?? polishOutcome?.FallbackReason,
                PolishProviderId: polishOutcome?.ProviderId,
                PolishModelId: polishOutcome?.ModelId,
                PolishUsedCloud: polishOutcome?.UsedCloud ?? false,
                Speakers: labels,
                SpeakerNotice: speakerNotice,
                // Content-free: the log tells a stopped run from a finished one by this code.
                Error: stopped is null ? null : new AppError(AppErrorCode.Cancelled, AppErrorStage.Session, CanRetry: false));
        }
        // EVERY WAY OUT KEEPS THE WORDS SO FAR. A Stop during the clean-up, or a file that stops
        // reading part way (a damaged recording, a drive unplugged), used to escape this method and
        // throw away every piece already transcribed. Ref: #211.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Ended(FileTranscriptionOutcome.Cancelled);
        }
        catch (TranscriptionEngineException exception)
        {
            return Ended(FileTranscriptionOutcome.Failed, exception.Error);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return Ended(FileTranscriptionOutcome.Failed);
        }
    }

    // Passed straight on: Progress<T> would post each report to whatever thread built it, out of order with the rest.
    private sealed class Heard(Action<TimeSpan> report) : IProgress<TimeSpan>
    {
        public void Report(TimeSpan value) => report(value);
    }

    /// <summary>
    /// Who said which words, or why that cannot be shown. One voice is neither: the file then reads as it always did.
    /// </summary>
    private static async Task<(IReadOnlyList<SpeakerTurn>? Turns, SpeakerNotice Notice)> FindSpeakersAsync(
        Func<IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>> speakers,
        string rawText,
        TranscriptTimingSidecar? timing,
        IProgress<TimeSpan> heardSoFar,
        CancellationToken cancellationToken)
    {
        SpeakerDetectionResult heard;
        try
        {
            heard = await speakers(heardSoFar, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            return (null, SpeakerNotice.Failed);
        }

        if (heard.Outcome != SpeakerDetectionOutcome.Completed)
        {
            return (null, heard.Outcome == SpeakerDetectionOutcome.Stalled ? SpeakerNotice.DidNotFinish : SpeakerNotice.Failed);
        }

        var assembly = SpeakerTurnAssembler.Assemble(rawText, timing, heard.Segments);
        return assembly.Outcome switch
        {
            SpeakerAssemblyOutcome.Labelled => (assembly.Turns, SpeakerNotice.None),
            SpeakerAssemblyOutcome.OneVoice => (null, SpeakerNotice.None),
            SpeakerAssemblyOutcome.NoWordTimes => (null, SpeakerNotice.NoWordTimes),
            SpeakerAssemblyOutcome.NoVoices => (null, SpeakerNotice.Failed),
        };
    }

    /// <summary>
    /// Each turn through the same clean-up as a whole transcript. One cleaned away to nothing goes, and what then
    /// stands together of one voice is one turn. Null when fewer than two voices still have words.
    /// </summary>
    private static async Task<IReadOnlyList<SpeakerTurn>?> FinishTurnsAsync(
        FileTranscriptionEnvironment environment,
        Transcript joined,
        IReadOnlyList<SpeakerTurn> heard,
        CancellationToken cancellationToken)
    {
        var turns = new List<SpeakerTurn>(heard.Count);
        foreach (var turn in heard)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = (await environment.Finish(joined with { Text = turn.Text }, cancellationToken).ConfigureAwait(false)).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (turns.Count > 0 && turns[^1].Voice == turn.Voice)
            {
                turns[^1] = turns[^1] with { EndMs = turn.EndMs, Text = $"{turns[^1].Text} {text}" };
            }
            else
            {
                turns.Add(turn with { Text = text });
            }
        }

        return turns.Where(turn => turn.Voice != SpeakerTurn.Both).Select(turn => turn.Voice).Distinct().Skip(1).Any()
            ? turns
            : null;
    }

    /// <summary>The turns as saved: placed in the text before AI Polish, and reading as they are now shown.</summary>
    private static SpeakerLabels Label(IReadOnlyList<SpeakerTurn> unpolished, IReadOnlyList<string>? shown)
    {
        var placed = new SpeakerTurn[unpolished.Count];
        var start = 0;
        for (var index = 0; index < unpolished.Count; index++)
        {
            var turn = unpolished[index];
            placed[index] = turn with { Start = start, End = start + turn.Text.Length, Text = shown?[index] ?? turn.Text };
            start += turn.Text.Length + SpeakerLabels.TurnSeparator.Length;
        }

        return new SpeakerLabels(
            TranscriptTimingSidecar.ComputeTextSha256(SpeakerLabels.Join(unpolished)),
            placed,
            new Dictionary<int, string>());
    }

    private static TimeSpan Seconds(long samples) => TimeSpan.FromSeconds(samples / (double)AudioPieceCutter.SampleRate);

    private static TranscriptTokenTiming[]? ShiftPieceTokenTimings(
        IReadOnlyList<TranscriptTokenTiming>? pieceTimings,
        TimeSpan pieceStart,
        TimeSpan pieceEnd)
    {
        if (pieceTimings is null || pieceTimings.Count == 0)
        {
            return null;
        }

        var maxSupported = TimeSpan.FromMilliseconds(TranscriptTimingSidecar.MaxSupportedTimestampMs);
        var effectiveEnd = pieceEnd > maxSupported ? maxSupported : pieceEnd;
        var shifted = new List<TranscriptTokenTiming>(pieceTimings.Count);
        foreach (var token in pieceTimings)
        {
            if (token is null || token.End < token.Start)
            {
                continue;
            }

            var start = pieceStart + token.Start;
            var end = pieceStart + token.End;
            if (start < pieceStart)
            {
                start = pieceStart;
            }

            if (start > effectiveEnd)
            {
                start = effectiveEnd;
            }

            if (end > effectiveEnd)
            {
                end = effectiveEnd;
            }

            if (end < start)
            {
                end = start;
            }

            shifted.Add(token with { Start = start, End = end });
        }

        return shifted.Count == 0 ? null : [.. shifted];
    }
}
