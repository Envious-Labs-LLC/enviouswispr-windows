using System.Diagnostics;

namespace EnviousWispr.Core.Diagnostics;

/// <summary>Why an open Transcribe a File attempt ended.</summary>
public enum FileImportJourneyEnd
{
    NewFile = 0,
    StartOver = 1,
    AppExit = 2,
}

/// <summary>How a file entered a Transcribe a File attempt.</summary>
public enum FileImportJourneySource
{
    File = 0,
    Drop = 1,
    Incoming = 2,
}

/// <summary>Furthest workflow step reached in a Transcribe a File attempt.</summary>
public enum FileImportJourneyStep
{
    ChooseFile = 1,
    SetUp = 2,
    Transcribing = 3,
    Done = 4,
}

/// <summary>
/// Wire format helpers for <see cref="FileImportJourneySummary"/>.
/// </summary>
public static class FileImportJourneyWireNames
{
    public static string ToWireValue(this FileImportJourneyEnd end) => end switch
    {
        FileImportJourneyEnd.NewFile => "new_file",
        FileImportJourneyEnd.StartOver => "start_over",
        FileImportJourneyEnd.AppExit => "app_exit",
        _ => "app_exit",
    };

    public static string ToWireValue(this FileImportJourneySource source) => source switch
    {
        FileImportJourneySource.File => "file",
        FileImportJourneySource.Drop => "drop",
        FileImportJourneySource.Incoming => "incoming",
        _ => "file",
    };

    public static string ToWireValue(this FileImportJourneyStep step) => step switch
    {
        FileImportJourneyStep.ChooseFile => "choose_file",
        FileImportJourneyStep.SetUp => "setup",
        FileImportJourneyStep.Transcribing => "transcribing",
        FileImportJourneyStep.Done => "done",
        _ => "choose_file",
    };
}

/// <summary>
/// One shape-only PostHog <c>file_import_journey</c> summary for a completed or exited Transcribe a File attempt.
/// Never carries file names, paths, transcript words, keys, or speaker names.
/// </summary>
public sealed record FileImportJourneySummary(
    FileImportJourneyEnd End,
    FileImportJourneySource? Source,
    int ScreenOpens,
    bool FileReady,
    string? UploadRefusal,
    FileImportJourneyStep FurthestStep,
    int BackMoves,
    double PolishSeconds,
    string? PolishBlocked,
    bool PolishChangedInWizard,
    int StartRequests,
    int Starts,
    double? StartSeconds,
    bool? PolishFollowsDictation,
    int Repolishes,
    string? LastStartRefusal,
    bool Stopped,
    bool ResultAvailable,
    int CopyPresses,
    int SavesTxt,
    int SavesSrt,
    int SavesVtt,
    bool PlayedAudio = false)
{
    public bool Started => Starts > 0;

    /// <summary>
    /// Converts this summary into PostHog properties, omitting null optional keys and never adding <c>$value</c>.
    /// </summary>
    public Dictionary<string, object?> ToProperties()
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["end"] = End.ToWireValue(),
            ["screen_opens"] = ScreenOpens,
            ["file_ready"] = FileReady,
            ["furthest_step"] = FurthestStep.ToWireValue(),
            ["back_moves"] = BackMoves,
            ["polish_seconds"] = PolishSeconds,
            ["polish_changed_in_wizard"] = PolishChangedInWizard,
            ["start_requests"] = StartRequests,
            ["starts"] = Starts,
            ["started"] = Started,
            ["repolishes"] = Repolishes,
            ["stopped"] = Stopped,
            ["result_available"] = ResultAvailable,
            ["copy_presses"] = CopyPresses,
            ["saves_txt"] = SavesTxt,
            ["saves_srt"] = SavesSrt,
            ["saves_vtt"] = SavesVtt,
            ["played_audio"] = PlayedAudio,
        };

        if (Source is { } source)
        {
            props["source"] = source.ToWireValue();
        }

        if (!string.IsNullOrWhiteSpace(UploadRefusal))
        {
            props["upload_refusal"] = UploadRefusal;
        }

        if (!string.IsNullOrWhiteSpace(PolishBlocked))
        {
            props["polish_blocked"] = PolishBlocked;
        }

        if (StartSeconds is { } startSeconds)
        {
            props["start_seconds"] = startSeconds;
        }

        if (PolishFollowsDictation is { } followsDictation)
        {
            props["polish_follows_dictation"] = followsDictation;
        }

        if (!string.IsNullOrWhiteSpace(LastStartRefusal))
        {
            props["last_start_refusal"] = LastStartRefusal;
        }

        return props;
    }
}

/// <summary>
/// Thread-safe monotonic tracker for the currently open Transcribe a File attempt.
/// Enforces the #5498 privacy opt-out latch so an attempt that ever saw usage metrics off is never emitted.
/// </summary>
public sealed class FileImportJourneyTracker
{
    private readonly Lock _gate = new();
    private readonly Func<bool> _isUsageMetricsEnabled;
    private readonly Func<TimeSpan> _monotonicNow;
    private readonly long _epochTimestamp;

    private AttemptState? _attempt;
    private bool _isScreenVisible;
    private bool _isPolishActive = true;
    private string? _currentPolishBlock;

    public FileImportJourneyTracker(
        Func<bool> isUsageMetricsEnabled,
        Func<TimeSpan>? monotonicNow = null)
    {
        ArgumentNullException.ThrowIfNull(isUsageMetricsEnabled);
        _isUsageMetricsEnabled = isUsageMetricsEnabled;
        _epochTimestamp = Stopwatch.GetTimestamp();
        _monotonicNow = monotonicNow ?? (() => Stopwatch.GetElapsedTime(_epochTimestamp));
    }

    public bool HasPick
    {
        get
        {
            lock (_gate)
            {
                return _attempt?.Source is not null;
            }
        }
    }

    public void NoteScreenOpened(bool isPolishActive = true, string? polishBlock = null)
    {
        lock (_gate)
        {
            var now = ReadNowLocked();
            _isScreenVisible = true;
            _isPolishActive = isPolishActive;
            _currentPolishBlock = NormalizeCategory(polishBlock);

            var attempt = OpenOrContinueAttemptLocked();
            attempt.ScreenOpens += 1;
            attempt.PolishBlockNow = _currentPolishBlock;
            UpdatePolishClockLocked(attempt, now);
        }
    }

    public void NoteScreenVisibility(bool isVisible, bool isPolishActive, string? polishBlock = null)
    {
        lock (_gate)
        {
            var now = ReadNowLocked();
            _isScreenVisible = isVisible;
            _isPolishActive = isPolishActive;
            _currentPolishBlock = NormalizeCategory(polishBlock);

            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.PolishBlockNow = _currentPolishBlock;
            UpdatePolishClockLocked(attempt, now);
        }
    }

    public void NotePolishState(bool isPolishActive, string? polishBlock)
    {
        lock (_gate)
        {
            var now = ReadNowLocked();
            _isPolishActive = isPolishActive;
            _currentPolishBlock = NormalizeCategory(polishBlock);

            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.PolishBlockNow = _currentPolishBlock;
            UpdatePolishClockLocked(attempt, now);
        }
    }

    public void NotePolishChoiceChanged()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.PolishChangedInWizard = true;
        }
    }

    public void NoteFilePickedAndReady(FileImportJourneySource source)
    {
        lock (_gate)
        {
            var now = ReadNowLocked();
            var attempt = OpenOrContinueAttemptLocked();
            attempt.Source = source;
            attempt.FileReadyAt = now;
            UpdatePolishClockLocked(attempt, now);
        }
    }

    public void NoteUploadRefusal(FileImportJourneySource source, string category)
    {
        lock (_gate)
        {
            var now = ReadNowLocked();
            var attempt = OpenOrContinueAttemptLocked();
            attempt.Source ??= source;
            RecordRefusalLocked(attempt, category);
            UpdatePolishClockLocked(attempt, now);
        }
    }

    public void NoteBackMove()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.BackMoves += 1;
        }
    }

    public void NoteStartRequested()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            var now = ReadNowLocked();
            attempt.StartRequests += 1;
            attempt.PendingStartPressedAt = now;
        }
    }

    public void NoteAdmitted(bool polishFollowsDictation)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            if (attempt.PendingStartPressedAt is { } pressedAt)
            {
                attempt.PendingStartPressedAt = null;
                attempt.Starts += 1;
                if (attempt.FirstStartPressedAt is null)
                {
                    attempt.FirstStartPressedAt = pressedAt;
                    attempt.PolishFollowsDictation = polishFollowsDictation;
                }
            }

            AdvanceStepLocked(attempt, FileImportJourneyStep.Transcribing);
        }
    }

    public void NoteStartRefused(string category)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.StartRequests += 1;
            attempt.PendingStartPressedAt = null;
            var normalized = NormalizeCategory(category);
            if (normalized is not null)
            {
                attempt.LastStartRefusal = normalized;
            }
        }
    }

    public void NoteRefusal(string category)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            RecordRefusalLocked(attempt, category);
        }
    }

    public void NoteStepReached(FileImportJourneyStep step)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            AdvanceStepLocked(attempt, step);
        }
    }

    public void NoteStopped()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.Stopped = true;
            attempt.PendingStartPressedAt = null;
        }
    }

    public void NoteResultAvailable()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.ResultAvailable = true;
        }
    }

    /// <summary>The file was played at least once. Never how often, or which part.</summary>
    public void NoteAudioPlayed()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.PlayedAudio = true;
        }
    }

    /// <summary>A transcript already on the page was sent through AI Polish again.</summary>
    public void NoteRepolished()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.Repolishes += 1;
        }
    }

    public void NoteCopyPressed()
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            attempt.CopyPresses += 1;
        }
    }

    /// <summary>
    /// Records one confirmed save classified strictly by file extension (<c>.srt</c>, <c>.vtt</c>, or <c>.txt</c>).
    /// Never stores the file name or path.
    /// </summary>
    public void NoteSaved(string? fileNameOrExtension)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return;
            }

            PollUsageMetricsLocked(attempt);
            var extension = ExtractLowercaseExtension(fileNameOrExtension);
            switch (extension)
            {
                case ".srt":
                    attempt.SavesSrt += 1;
                    break;
                case ".vtt":
                    attempt.SavesVtt += 1;
                    break;
                default:
                    attempt.SavesTxt += 1;
                    break;
            }
        }
    }

    /// <summary>
    /// Applies a live Share usage metrics preference change onto any open attempt.
    /// Turning it off permanently prevents the open attempt from emitting, even if turned back on later.
    /// </summary>
    public void NoteUsageMetricsEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (!enabled && _attempt is { } attempt)
            {
                attempt.MayEmit = false;
            }
        }
    }

    public FileImportJourneySummary? CompleteIfPicked(FileImportJourneyEnd end) =>
        CompleteCore(end, requirePick: true);

    public FileImportJourneySummary? Complete(FileImportJourneyEnd end) =>
        CompleteCore(end, requirePick: false);

    public FileImportJourneySummary? CompleteForExit() =>
        CompleteCore(FileImportJourneyEnd.AppExit, requirePick: false);

    private FileImportJourneySummary? CompleteCore(FileImportJourneyEnd end, bool requirePick)
    {
        lock (_gate)
        {
            if (_attempt is not { } attempt)
            {
                return null;
            }

            if (requirePick && attempt.Source is null)
            {
                return null;
            }

            PollUsageMetricsLocked(attempt);
            var now = ReadNowLocked();
            _attempt = null;

            ClosePolishClockLocked(attempt, now);
            if (!attempt.MayEmit || (attempt.ScreenOpens == 0 && !attempt.FileReady))
            {
                return null;
            }

            double? startSeconds = attempt.FirstStartPressedAt is { } pressed && attempt.FileReadyAt is { } ready
                ? Math.Max(0d, (pressed - ready).TotalSeconds)
                : null;

            return new FileImportJourneySummary(
                End: end,
                Source: attempt.Source,
                ScreenOpens: attempt.ScreenOpens,
                FileReady: attempt.FileReady,
                UploadRefusal: attempt.UploadRefusal,
                FurthestStep: attempt.FurthestStep,
                BackMoves: attempt.BackMoves,
                PolishSeconds: attempt.PolishSeconds,
                PolishBlocked: attempt.PolishBlocked,
                PolishChangedInWizard: attempt.PolishChangedInWizard,
                StartRequests: attempt.StartRequests,
                Starts: attempt.Starts,
                StartSeconds: startSeconds,
                PolishFollowsDictation: attempt.PolishFollowsDictation,
                Repolishes: attempt.Repolishes,
                LastStartRefusal: attempt.LastStartRefusal,
                Stopped: attempt.Stopped,
                ResultAvailable: attempt.ResultAvailable,
                CopyPresses: attempt.CopyPresses,
                SavesTxt: attempt.SavesTxt,
                SavesSrt: attempt.SavesSrt,
                SavesVtt: attempt.SavesVtt,
                PlayedAudio: attempt.PlayedAudio);
        }
    }

    private AttemptState OpenOrContinueAttemptLocked()
    {
        if (_attempt is { } existing)
        {
            PollUsageMetricsLocked(existing);
            return existing;
        }

        var created = new AttemptState
        {
            MayEmit = _isUsageMetricsEnabled(),
            PolishBlockNow = _currentPolishBlock,
        };
        _attempt = created;
        return created;
    }

    private void PollUsageMetricsLocked(AttemptState attempt)
    {
        if (!_isUsageMetricsEnabled())
        {
            attempt.MayEmit = false;
        }
    }

    private void UpdatePolishClockLocked(AttemptState attempt, TimeSpan now)
    {
        var shouldRun = _isScreenVisible && _isPolishActive;
        if (!shouldRun)
        {
            ClosePolishClockLocked(attempt, now);
            return;
        }

        attempt.PolishVisibleSince ??= now;
    }

    private static void ClosePolishClockLocked(AttemptState attempt, TimeSpan now)
    {
        if (attempt.PolishVisibleSince is not { } since)
        {
            return;
        }

        var delta = now - since;
        if (delta > TimeSpan.Zero)
        {
            attempt.PolishSeconds += delta.TotalSeconds;
        }

        attempt.PolishVisibleSince = null;
        if (attempt.PolishBlockNow is not null)
        {
            attempt.PolishBlocked = attempt.PolishBlockNow;
        }
    }

    private static void RecordRefusalLocked(AttemptState attempt, string category)
    {
        var normalized = NormalizeCategory(category);
        if (attempt.PendingStartPressedAt is not null)
        {
            attempt.PendingStartPressedAt = null;
            if (normalized is not null)
            {
                attempt.LastStartRefusal = normalized;
            }
        }
        else if (!attempt.FileReady && normalized is not null)
        {
            attempt.UploadRefusal = normalized;
        }
    }

    private static void AdvanceStepLocked(AttemptState attempt, FileImportJourneyStep nextStep)
    {
        if ((int)nextStep > (int)attempt.FurthestStep)
        {
            attempt.FurthestStep = nextStep;
        }
    }

    private TimeSpan ReadNowLocked()
    {
        var reading = _monotonicNow();
        return reading < TimeSpan.Zero ? TimeSpan.Zero : reading;
    }

    private static string? NormalizeCategory(string? category) =>
        string.IsNullOrWhiteSpace(category) ? null : category.Trim();

    private static string ExtractLowercaseExtension(string? fileNameOrExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrExtension))
        {
            return ".txt";
        }

        var extension = Path.GetExtension(fileNameOrExtension.Trim());
        return string.IsNullOrWhiteSpace(extension) ? ".txt" : extension.ToLowerInvariant();
    }

    private sealed class AttemptState
    {
        public bool MayEmit { get; set; } = true;
        public int ScreenOpens { get; set; }
        public FileImportJourneySource? Source { get; set; }
        public TimeSpan? FileReadyAt { get; set; }
        public bool FileReady => FileReadyAt is not null;
        public string? UploadRefusal { get; set; }
        public FileImportJourneyStep FurthestStep { get; set; } = FileImportJourneyStep.ChooseFile;
        public int BackMoves { get; set; }
        public double PolishSeconds { get; set; }
        public TimeSpan? PolishVisibleSince { get; set; }
        public string? PolishBlockNow { get; set; }
        public string? PolishBlocked { get; set; }
        public bool PolishChangedInWizard { get; set; }
        public int StartRequests { get; set; }
        public int Starts { get; set; }
        public TimeSpan? FirstStartPressedAt { get; set; }
        public bool? PolishFollowsDictation { get; set; }
        public TimeSpan? PendingStartPressedAt { get; set; }
        public string? LastStartRefusal { get; set; }
        public bool Stopped { get; set; }
        public bool ResultAvailable { get; set; }
        public int CopyPresses { get; set; }
        public int SavesTxt { get; set; }
        public int SavesSrt { get; set; }
        public int SavesVtt { get; set; }
        public bool PlayedAudio { get; set; }
        public int Repolishes { get; set; }
    }
}
