using System.Security;
using System.Text;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// Generates EnviousMeet Markdown summaries using the user's configured summary provider,
/// incorporating optional "About you" identity context, chunked map-reduce for long transcripts,
/// typed overflow/truncation failures, and non-destructive Compare staging (#4719).
/// </summary>
public sealed class MeetingSummaryService
{
    public const int MaxTitleLength = 80;
    public const int DefaultChunkCharacters = 18_000;
    public const int StrictChunkCharacters = 8_000;

    private static readonly (string Open, string Close)[] TitleWrappers =
    [
        ("\"", "\""),
        ("“", "”"),
        ("'", "'"),
        ("**", "**"),
    ];

    private const string InstructionsStart =
        "Write a short, plain summary in the transcript's language. Use only what the transcript and " +
        "the notes say; never add facts, names, decisions or action items that are not there. An action " +
        "item belongs to the person who said they would do it; name an owner only when the transcript makes " +
        "clear who it is. ";

    private const string UntoldLabels =
        "Labels like \"You\" refer to the user when speaking and \"Call audio\" to remote participants. ";

    private const string InstructionsEnd =
        "Use any \"About you\" or \"Call with\" details only to spell names and roles correctly; " +
        "never report them as something that was said.";

    private const string FinalShapeInstructions =
        "Start with one line \"Title: \" followed by a short name for this meeting, at most eight words, " +
        "in the language of the transcript (keep the English word \"Title:\"). Then write the summary in " +
        "Markdown with these sections, leaving out any section that has nothing:\n" +
        "## Overview (two or three sentences)\n" +
        "## Key points (bullets)\n" +
        "## Decisions (bullets)\n" +
        "## Action items (bullets; name the owner when someone said they would do it)";

    // Ollama answers one request at a time, so a second meeting waits here instead of using up its time limit there.
    private static readonly SemaphoreSlim OllamaTurn = new(1, 1);
    private readonly IMeetingStore _store;
    private readonly Func<MeetingPreferences> _getPreferences;
    private readonly Func<MeetingPreferences, IPromptCompletionProvider?> _createProvider;
    private readonly Func<MeetingPreferences, IPromptCompletionProvider?> _createAutomaticProvider;
    private readonly Action<Exception>? _onAutomaticFault;
    private readonly TimeProvider _timeProvider;
    private readonly Func<Guid, string, CancellationToken, Task> _applySuggestedTitle;

    public MeetingSummaryService(
        IMeetingStore store,
        Func<MeetingPreferences> getPreferences,
        Func<MeetingPreferences, IPromptCompletionProvider?> createProvider,
        Func<Guid, string, CancellationToken, Task> applySuggestedTitle,
        TimeProvider? timeProvider = null,
        Func<MeetingPreferences, IPromptCompletionProvider?>? createAutomaticProvider = null,
        Action<Exception>? onAutomaticFault = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _getPreferences = getPreferences ?? throw new ArgumentNullException(nameof(getPreferences));
        _createProvider = createProvider ?? throw new ArgumentNullException(nameof(createProvider));
        _applySuggestedTitle = applySuggestedTitle ?? throw new ArgumentNullException(nameof(applySuggestedTitle));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _createAutomaticProvider = createAutomaticProvider ?? _createProvider;
        _onAutomaticFault = onAutomaticFault;
    }

    /// <param name="waitsForTurn">Told true when another summary is being written first, and false at this one's turn.</param>
    /// <param name="automatic">Set when the app writes this one by itself, which never offers a comparison.</param>
    public async Task<MeetingSummaryOutcome> GenerateSummaryAsync(
        Guid meetingId,
        IProgress<bool>? waitsForTurn = null,
        MeetingAutoSummaryRun? automatic = null,
        CancellationToken cancellationToken = default)
    {
        // Read when asked for: a summary that waits its turn goes where the person sent it, not where a later
        // choice points, which may be off this PC.
        var preferences = _getPreferences();
        if (preferences.SummaryProvider != PolishProvider.Ollama)
        {
            return await WriteAndSettleAsync(meetingId, preferences, automatic, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var waits = !OllamaTurn.Wait(0, CancellationToken.None);
        if (waits)
        {
            waitsForTurn?.Report(true);
            await OllamaTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // Inside, so a listener that throws cannot keep the turn.
            if (waits)
            {
                waitsForTurn?.Report(false);
            }

            return await WriteAndSettleAsync(meetingId, preferences, automatic, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            OllamaTurn.Release();
        }
    }

    /// <summary>
    /// A try that ended, either way, is no longer owed, and a failed one is said on the meeting. One that was
    /// stopped (the app closing, or the automatic one no longer wanted) leaves both as they are.
    /// </summary>
    private async Task<MeetingSummaryOutcome> WriteAndSettleAsync(
        Guid meetingId,
        MeetingPreferences preferences,
        MeetingAutoSummaryRun? automatic,
        CancellationToken cancellationToken)
    {
        MeetingSummaryOutcome outcome;
        try
        {
            outcome = await WriteSummaryAsync(meetingId, preferences, automatic, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (automatic is not null &&
            !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Nobody pressed for this one, so whatever went wrong, the try has failed and is said on the meeting.
            // Left owed, it would be tried again at every start and meet the same end (#904).
            _onAutomaticFault?.Invoke(exception);
            outcome = MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // A summary that cannot be saved has failed like any other, and is not asked for again to save it.
            outcome = MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed);
        }

        if (outcome.FailureReason != MeetingSummaryFailureReason.Cancelled)
        {
            MeetingSummaryFailureReason? failure = outcome.Succeeded ? null : outcome.FailureReason;
            await _store.UpdateAsync(
                meetingId,
                record => !record.SummaryPending && record.SummaryFailure == failure && failure is null
                    ? null
                    : record with
                    {
                        SummaryPending = false,
                        SummaryPendingFor = null,
                        SummaryFailure = failure,
                        SummaryFailureProvider = failure is null ? null : preferences.SummaryProvider,
                    },
                CancellationToken.None).ConfigureAwait(false);
        }

        return outcome;
    }

    private async Task<MeetingSummaryOutcome> WriteSummaryAsync(
        Guid meetingId,
        MeetingPreferences preferences,
        MeetingAutoSummaryRun? automatic,
        CancellationToken cancellationToken)
    {
        var record = await _store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed);
        }

        string notes;
        try
        {
            notes = await _store.LoadNotesAsync(meetingId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.NotesUnreadable);
        }

        var transcript = record.TranscriptText;
        if (string.IsNullOrWhiteSpace(transcript) && string.IsNullOrWhiteSpace(notes))
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.EmptyTranscript);
        }

        if (preferences.SummaryProvider == PolishProvider.None)
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.ProviderNotConfigured);
        }

        if (preferences.SummaryProvider.IsBuiltInLocal())
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.UnsupportedModel);
        }

        var provider = (automatic is null ? _createProvider : _createAutomaticProvider)(preferences);
        if (provider is null)
        {
            return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.ProviderNotConfigured);
        }

        if (automatic is not null)
        {
            provider = automatic.Guard(provider, preferences);
        }

        var callWithLine = MeetingCallerFormatter.FormatSummaryCallWithLine(record.CallParties);
        await using (provider.ConfigureAwait(false))
        {
            var completion = await RunSummarizeWithChunkFallbackAsync(
                provider,
                preferences,
                Instructions(record),
                transcript,
                notes,
                callWithLine,
                cancellationToken).ConfigureAwait(false);

            if (!completion.Succeeded || string.IsNullOrWhiteSpace(completion.Content))
            {
                return MeetingSummaryOutcome.Failed(MapFailure(completion), completion.Error);
            }

            var (title, body) = SplitTitle(completion.Content);
            if (string.IsNullOrWhiteSpace(body))
            {
                return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed);
            }

            var latestRecord = await _store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
            if (latestRecord is null || latestRecord.DeletionRequested)
            {
                return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed);
            }

            var existingSummary = await _store.LoadSummaryAsync(meetingId, cancellationToken).ConfigureAwait(false);

            // The app's own try is dropped quietly when the meeting got a summary meanwhile, or is being
            // transcribed again: it never asks the person to choose between two.
            if (automatic is not null && (!latestRecord.SummaryPending || !string.IsNullOrWhiteSpace(existingSummary)))
            {
                return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Cancelled);
            }

            if (string.IsNullOrWhiteSpace(existingSummary))
            {
                await _store.SaveSummaryAsync(meetingId, body, cancellationToken).ConfigureAwait(false);
                await KeepSpeakerRevisionAsync(meetingId, record.SpeakerRevision, cancellationToken).ConfigureAwait(false);
                await _store.ClearSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);
                await ApplyTitleAsync(meetingId, title, cancellationToken).ConfigureAwait(false);
                return MeetingSummaryOutcome.SavedDirectly(body, title);
            }

            var candidate = new MeetingSummaryCandidate(
                existingSummary,
                body,
                title,
                _timeProvider.GetUtcNow(),
                record.SpeakerRevision);
            await _store.SaveSummaryCandidateAsync(meetingId, candidate, cancellationToken).ConfigureAwait(false);
            return MeetingSummaryOutcome.PendingCompare(body, title);
        }
    }

    public async Task<bool> AcceptCandidateAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default)
    {
        var candidate = await _store.LoadSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (candidate is null || string.IsNullOrWhiteSpace(candidate.ProposedSummary))
        {
            return false;
        }

        await _store.SaveSummaryAsync(meetingId, candidate.ProposedSummary, cancellationToken).ConfigureAwait(false);
        await KeepSpeakerRevisionAsync(meetingId, candidate.SpeakerRevision, cancellationToken).ConfigureAwait(false);
        await _store.ClearSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);

        await ApplyTitleAsync(meetingId, candidate.ProposedTitle, cancellationToken).ConfigureAwait(false);

        return true;
    }

    public Task KeepCurrentAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default) =>
        _store.ClearSummaryCandidateAsync(meetingId, cancellationToken);

    /// <summary>Which change of the typed names the saved summary was written from. Ref: #837.</summary>
    private Task<MeetingRecord?> KeepSpeakerRevisionAsync(Guid meetingId, int revision, CancellationToken cancellationToken) =>
        _store.UpdateAsync(
            meetingId,
            record => record.SummarySpeakerRevision == revision ? null : record with { SummarySpeakerRevision = revision },
            cancellationToken);

    /// <summary>
    /// The instructions. Where a name was typed, or several people spoke at the user's microphone, they say from the
    /// meeting's own lines which label is the user and which are other people: a summary must not give the user's
    /// promises to somebody else. Every other meeting reads as before. Ref: #837.
    /// </summary>
    public static string Instructions(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return InstructionsStart + Labels(record) + InstructionsEnd;
    }

    private static string Labels(MeetingRecord record)
    {
        if (record.Turns.All(turn => turn.Voice is null))
        {
            return UntoldLabels;
        }

        string[] Of(MeetingTrackKind side, bool voiced) =>
            [.. record.Turns
                .Where(turn => turn.Track == side && (voiced ? turn.Voice is > SpeakerTurn.Both : turn.Voice is null))
                .OrderBy(turn => turn.Voice)
                .Select(turn => $"\"{MeetingSpeakerLabel.Of(turn.Track, turn.Voice, record.SpeakerNames)}\"")
                .Distinct(StringComparer.Ordinal)];

        static string Listed(string[] labels, string one, string several) =>
            labels.Length == 0 ? string.Empty
            : labels.Length == 1 ? $"{labels[0]} {one} "
            : $"{string.Join(", ", labels[..^1])} and {labels[^1]} {several} ";

        string CallPeople() =>
            Listed(
                Of(MeetingTrackKind.System, voiced: true),
                "is a person on the call, not the user.",
                "are people on the call, not the user.") +
            Listed(Of(MeetingTrackKind.System, voiced: false), "is the remote participants.", "are the remote participants.");

        var sb = new StringBuilder();
        var room = Of(MeetingTrackKind.Microphone, voiced: true);
        if (room.Length > 0)
        {
            sb.Append(Listed(
                room,
                "is a person speaking at the user's microphone, who may or may not be the user.",
                "are people speaking at the user's microphone; which of them is the user is not known."));
            sb.Append(CallPeople());
        }
        else
        {
            // Only a typed name is spelled out. With just the labels the app gave, a sentence naming "Speaker 1" made
            // the summary of a short meeting drop its Key points section in most answers; the sentence a meeting
            // always had does not, and each action item still goes to the right person. Ref: #837.
            sb.Append(UntoldLabels);
            if (record.SpeakerNames is { Count: > 0 })
            {
                sb.Append(Listed(Of(MeetingTrackKind.Microphone, voiced: false), "is the user.", "are the user."));
                sb.Append(CallPeople());
            }
        }

        if (record.Turns.Any(turn => turn.Voice == SpeakerTurn.Both))
        {
            sb.Append("\"Both\" marks words said by several people at once. ");
        }

        return sb.ToString();
    }

    // Whether the meeting still has no title is decided by whoever writes it, so History is written with it.
    private Task ApplyTitleAsync(Guid meetingId, string? suggestedTitle, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(suggestedTitle)
            ? Task.CompletedTask
            : _applySuggestedTitle(meetingId, suggestedTitle, cancellationToken);

    private static async Task<PromptCompletionResult> RunSummarizeWithChunkFallbackAsync(
        IPromptCompletionProvider provider,
        MeetingPreferences preferences,
        string instructions,
        string transcript,
        string notes,
        string? callWithLine,
        CancellationToken cancellationToken)
    {
        var first = await RunSummarizeWithChunkSizeAsync(
            provider,
            preferences,
            instructions,
            transcript,
            notes,
            callWithLine,
            DefaultChunkCharacters,
            cancellationToken).ConfigureAwait(false);

        // Smaller parts may fit where these did not; an Ollama answer cut off is its window filling up too.
        // Tried once, and only when the parts would differ.
        var smallerPartsMayFit = first.Status == PromptCompletionStatus.InputTooLarge ||
            (first.Status == PromptCompletionStatus.OutputTruncated &&
             preferences.SummaryProvider == PolishProvider.Ollama);
        if (smallerPartsMayFit && transcript.Trim().Length > StrictChunkCharacters)
        {
            return await RunSummarizeWithChunkSizeAsync(
                provider,
                preferences,
                instructions,
                transcript,
                notes,
                callWithLine,
                StrictChunkCharacters,
                cancellationToken).ConfigureAwait(false);
        }

        return first;
    }

    private static async Task<PromptCompletionResult> RunSummarizeWithChunkSizeAsync(
        IPromptCompletionProvider provider,
        MeetingPreferences preferences,
        string instructions,
        string transcript,
        string notes,
        string? callWithLine,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        var aboutYouBlock = BuildAboutYouBlock(preferences);
        var normalizedTranscript = transcript.Trim();

        if (normalizedTranscript.Length <= chunkSize)
        {
            var systemPrompt = $"{instructions}\n\n{FinalShapeInstructions}";
            var userMessage = BuildSingleCallMessage(normalizedTranscript, notes, aboutYouBlock, callWithLine);
            return await provider.CompletePromptAsync(systemPrompt, userMessage, cancellationToken).ConfigureAwait(false);
        }

        var parts = SplitIntoParts(normalizedTranscript, chunkSize);
        var partSummaries = new List<string>(parts.Count);
        var partSystem =
            $"{instructions}\n\nSummarize only this part of the meeting into concise factual bullet points.";

        for (var i = 0; i < parts.Count; i++)
        {
            var partMessage = BuildPartMessage(parts[i], i + 1, parts.Count, aboutYouBlock, callWithLine);
            var partResult = await provider.CompletePromptAsync(partSystem, partMessage, cancellationToken)
                .ConfigureAwait(false);
            if (!partResult.Succeeded || string.IsNullOrWhiteSpace(partResult.Content))
            {
                return partResult;
            }

            partSummaries.Add(partResult.Content.Trim());
        }

        var reduceSystem = $"{instructions}\n\n{FinalShapeInstructions}";
        var reduceUser = BuildReduceMessage(partSummaries, notes, aboutYouBlock, callWithLine);
        return await provider.CompletePromptAsync(reduceSystem, reduceUser, cancellationToken).ConfigureAwait(false);
    }

    public static string BuildSingleCallMessage(
        string transcript,
        string notes,
        string? aboutYouBlock) =>
        BuildSingleCallMessage(transcript, notes, aboutYouBlock, callWithLine: null);

    public static string BuildSingleCallMessage(
        string transcript,
        string notes,
        string? aboutYouBlock,
        string? callWithLine)
    {
        var sb = new StringBuilder();
        AppendContextHeader(sb, aboutYouBlock, callWithLine);

        if (!string.IsNullOrWhiteSpace(notes))
        {
            sb.AppendLine("## User notes");
            sb.AppendLine(notes.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(transcript))
        {
            sb.AppendLine("## Transcript");
            sb.AppendLine(transcript.Trim());
        }

        return sb.ToString().Trim();
    }

    private static string BuildPartMessage(
        string partTranscript,
        int partNumber,
        int totalParts,
        string? aboutYouBlock,
        string? callWithLine)
    {
        var sb = new StringBuilder();
        AppendContextHeader(sb, aboutYouBlock, callWithLine);

        sb.Append("## Transcript part ").Append(partNumber).Append(" of ").Append(totalParts).AppendLine();
        sb.AppendLine(partTranscript);
        return sb.ToString().Trim();
    }

    private static string BuildReduceMessage(
        List<string> partSummaries,
        string notes,
        string? aboutYouBlock,
        string? callWithLine)
    {
        var sb = new StringBuilder();
        AppendContextHeader(sb, aboutYouBlock, callWithLine);

        if (!string.IsNullOrWhiteSpace(notes))
        {
            sb.AppendLine("## User notes");
            sb.AppendLine(notes.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("## Meeting part notes");
        for (var i = 0; i < partSummaries.Count; i++)
        {
            sb.Append("### Part ").AppendLine((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            sb.AppendLine(partSummaries[i]);
            sb.AppendLine();
        }

        return sb.ToString().Trim();
    }

    private static void AppendContextHeader(
        StringBuilder sb,
        string? aboutYouBlock,
        string? callWithLine)
    {
        if (!string.IsNullOrWhiteSpace(aboutYouBlock))
        {
            sb.AppendLine(aboutYouBlock);
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(callWithLine))
        {
            sb.AppendLine(callWithLine.Trim());
            sb.AppendLine();
        }
    }

    public static string? BuildAboutYouBlock(MeetingPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var name = preferences.SummaryUserName?.Trim();
        var context = preferences.SummaryUserContext?.Trim();
        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(context))
        {
            return null;
        }

        var sb = new StringBuilder("About you:");
        if (!string.IsNullOrEmpty(name))
        {
            sb.Append("\nName: ").Append(name);
        }

        if (!string.IsNullOrEmpty(context))
        {
            sb.Append("\nRole or company: ").Append(context);
        }

        return sb.ToString();
    }

    internal static IReadOnlyList<string> SplitIntoParts(string text, int maxChars)
    {
        var parts = new List<string>();
        var cursor = 0;
        while (cursor < text.Length)
        {
            var remaining = text.Length - cursor;
            if (remaining <= maxChars)
            {
                parts.Add(text[cursor..].Trim());
                break;
            }

            var splitAt = text.LastIndexOf('\n', cursor + maxChars - 1, Math.Min(maxChars, remaining));
            if (splitAt <= cursor)
            {
                splitAt = text.LastIndexOf(' ', cursor + maxChars - 1, Math.Min(maxChars, remaining));
            }

            if (splitAt <= cursor)
            {
                splitAt = cursor + maxChars;
            }

            parts.Add(text[cursor..splitAt].Trim());
            cursor = splitAt;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
            {
                cursor++;
            }
        }

        return parts;
    }

    public static (string? Title, string Summary) SplitTitle(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var normalized = answer.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n').ToList();
        var index = lines.FindIndex(line => !string.IsNullOrWhiteSpace(line));
        if (index < 0)
        {
            return (null, normalized.Trim());
        }

        var first = lines[index].Trim().TrimStart('#').Trim();
        if (first.Length > 4 &&
            ((first.StartsWith("**", StringComparison.Ordinal) && first.EndsWith("**", StringComparison.Ordinal)) ||
             (first.StartsWith("__", StringComparison.Ordinal) && first.EndsWith("__", StringComparison.Ordinal))))
        {
            first = first[2..^2].Trim();
        }
        else if (first.StartsWith("**", StringComparison.Ordinal) || first.StartsWith("__", StringComparison.Ordinal))
        {
            first = first[2..].Trim();
        }

        if (!first.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
        {
            return (null, normalized.Trim());
        }

        lines.RemoveAt(index);
        var summary = string.Join('\n', lines).Trim();
        var title = first["title:".Length..].Trim();
        if (title.StartsWith("**", StringComparison.Ordinal) || title.StartsWith("__", StringComparison.Ordinal))
        {
            title = title[2..].Trim();
        }

        foreach (var (open, close) in TitleWrappers)
        {
            if (title.Length > open.Length + close.Length &&
                title.StartsWith(open, StringComparison.Ordinal) &&
                title.EndsWith(close, StringComparison.Ordinal))
            {
                title = title[open.Length..^close.Length].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength || title.Contains('\n'))
        {
            return (null, summary);
        }

        return (title, summary);
    }

    private static MeetingSummaryFailureReason MapFailure(PromptCompletionResult result) => result.Status switch
    {
        PromptCompletionStatus.Unavailable when result.Error?.Code == AppErrorCode.PolishServerOutdated =>
            MeetingSummaryFailureReason.OllamaTooOld,
        PromptCompletionStatus.InputTooLarge => MeetingSummaryFailureReason.InputTooLarge,
        PromptCompletionStatus.OutputTruncated => MeetingSummaryFailureReason.OutputTruncated,
        PromptCompletionStatus.TimedOut => MeetingSummaryFailureReason.TimedOut,
        PromptCompletionStatus.Unavailable => MeetingSummaryFailureReason.ProviderUnavailable,
        PromptCompletionStatus.CredentialMissing => MeetingSummaryFailureReason.CredentialMissing,
        PromptCompletionStatus.Rejected => MeetingSummaryFailureReason.Rejected,
        PromptCompletionStatus.Cancelled => MeetingSummaryFailureReason.Cancelled,
        _ => MeetingSummaryFailureReason.Failed,
    };
}
