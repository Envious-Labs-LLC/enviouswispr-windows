using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// Generates EnviousMeet Markdown summaries using the user's configured summary provider,
/// incorporating optional "About you" identity context, chunked map-reduce for long transcripts,
/// typed overflow/truncation failures, and non-destructive Compare staging (#4719).
/// </summary>
public sealed partial class MeetingSummaryService
{
    public const int DefaultChunkCharacters = 18_000;
    public const int StrictChunkCharacters = 8_000;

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
        "Start with 2 lines in the language of the transcript (keep labels in English): " +
        "\"Title: \" (call type and who/client if known, e.g. \"Therapy with Edward\"; no dates) and " +
        "\"Subtitle: \" (1-2 sentence takeaway on what was discussed, decided, or planned). " +
        "The person in \"About you\" is the user: never name them in the title; name the other people, or " +
        "the topic. Then write the summary " +
        "in Markdown with these sections, leaving out any section that has nothing:\n" +
        "## Overview (two or three sentences)\n" +
        "## Key points (bullets)\n" +
        "## Decisions (bullets)\n" +
        "## Action items (bullets; name the owner when someone said they would do it)";

    // Local summary models (Ollama and EG-M) answer one request at a time so concurrent meetings wait
    // instead of competing for local memory/GPU or consuming their timeout waiting on the server.
    private static readonly SemaphoreSlim LocalTurn = new(1, 1);
    private static readonly AsyncLocal<bool> HoldingLocalTurn = new();
    private readonly IMeetingStore _store;
    private readonly Func<MeetingPreferences> _getPreferences;
    private readonly Func<MeetingPreferences, IPromptCompletionProvider?> _createProvider;
    private readonly Func<MeetingPreferences, IPromptCompletionProvider?> _createAutomaticProvider;
    private readonly Func<MeetingPreferences, bool, (IPromptCompletionProvider? Provider, MeetingSummaryFailureReason FailureReason)>? _resolveProvider;
    private readonly Func<string?>? _getCustomVocabularyHint;
    private readonly Func<IReadOnlyList<CustomWordEntry>>? _getCustomWords;
    private readonly Func<MeetingPreferences, bool>? _isLocalDestination;
    private readonly Func<bool>? _isEgMDownloadingOrActivating;
    private readonly Action<Exception>? _onFault;
    private readonly TimeProvider _timeProvider;
    private readonly Func<Guid, string?, string?, string, CancellationToken, Task> _applySummaryHeader;

    /// <param name="applySummaryHeader">
    /// Takes what a saved summary brings with it: the meeting, the name it suggests, the line that says what the
    /// meeting was about, and the summary they were written with.
    /// </param>
    /// <param name="onFault">Told of an error nobody foresaw, so that its kind can be noted.</param>
    /// <param name="resolveProvider">Optional resolver returning the provider alongside any pre-flight failure reason.</param>
    /// <param name="getCustomVocabularyHint">Optional formatted dictionary hint passed to <see cref="IEgMSummaryProvider"/>.</param>
    /// <param name="getCustomWords">Optional custom words formatted as a dictionary hint when <paramref name="getCustomVocabularyHint"/> is unset.</param>
    /// <param name="isLocalDestination">Optional predicate identifying local-execution summary destinations for turn serialization.</param>
    /// <param name="isEgMDownloadingOrActivating">Optional predicate returning true while EG-M is actively downloading or verifying on disk so automatic summaries stay queued.</param>
    public MeetingSummaryService(
        IMeetingStore store,
        Func<MeetingPreferences> getPreferences,
        Func<MeetingPreferences, IPromptCompletionProvider?> createProvider,
        Func<Guid, string?, string?, string, CancellationToken, Task> applySummaryHeader,
        TimeProvider? timeProvider = null,
        Func<MeetingPreferences, IPromptCompletionProvider?>? createAutomaticProvider = null,
        Action<Exception>? onFault = null,
        Func<MeetingPreferences, bool, (IPromptCompletionProvider? Provider, MeetingSummaryFailureReason FailureReason)>? resolveProvider = null,
        Func<string?>? getCustomVocabularyHint = null,
        Func<IReadOnlyList<CustomWordEntry>>? getCustomWords = null,
        Func<MeetingPreferences, bool>? isLocalDestination = null,
        Func<bool>? isEgMDownloadingOrActivating = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _getPreferences = getPreferences ?? throw new ArgumentNullException(nameof(getPreferences));
        _createProvider = createProvider ?? throw new ArgumentNullException(nameof(createProvider));
        _applySummaryHeader = applySummaryHeader ?? throw new ArgumentNullException(nameof(applySummaryHeader));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _createAutomaticProvider = createAutomaticProvider ?? createProvider;
        _onFault = onFault;
        _resolveProvider = resolveProvider;
        _getCustomVocabularyHint = getCustomVocabularyHint;
        _getCustomWords = getCustomWords;
        _isLocalDestination = isLocalDestination;
        _isEgMDownloadingOrActivating = isEgMDownloadingOrActivating;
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
        if (!ShouldSerializeAtEntry(preferences) || HoldingLocalTurn.Value)
        {
            return await WriteAndSettleAsync(meetingId, preferences, automatic, waitsForTurn, cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunWithLocalTurnAsync(
            waitsForTurn,
            () => WriteAndSettleAsync(meetingId, preferences, automatic, waitsForTurn, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private bool ShouldSerializeAtEntry(MeetingPreferences preferences) =>
        preferences.SummaryProvider is PolishProvider.Ollama or PolishProvider.EgM ||
        (_isLocalDestination?.Invoke(preferences) ?? false);

    private static async Task<T> RunWithLocalTurnAsync<T>(
        IProgress<bool>? waitsForTurn,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waits = !LocalTurn.Wait(0, CancellationToken.None);
        if (waits)
        {
            waitsForTurn?.Report(true);
            await LocalTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var previouslyHeld = HoldingLocalTurn.Value;
        HoldingLocalTurn.Value = true;
        try
        {
            // Inside, so a listener that throws cannot keep the turn.
            if (waits)
            {
                waitsForTurn?.Report(false);
            }

            return await action().ConfigureAwait(false);
        }
        finally
        {
            HoldingLocalTurn.Value = previouslyHeld;
            LocalTurn.Release();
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
        IProgress<bool>? waitsForTurn,
        CancellationToken cancellationToken)
    {
        MeetingSummaryOutcome outcome;
        try
        {
            outcome = await WriteSummaryAsync(meetingId, preferences, automatic, waitsForTurn, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Whatever went wrong, the try has failed and is said on the meeting. Unforeseen, it closed the app from
            // the button, and an automatic one stayed owed and met the same end at every start (#904, #907).
            _onFault?.Invoke(exception);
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
        IProgress<bool>? waitsForTurn,
        CancellationToken cancellationToken)
    {
        // Read before the notes, so notes changed in between count as newer than the summary.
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

        IPromptCompletionProvider? provider;
        var createFailure = preferences.SummaryProvider == PolishProvider.EgM
            ? MeetingSummaryFailureReason.EgMNotInstalled
            : MeetingSummaryFailureReason.ProviderNotConfigured;
        if (_resolveProvider is not null)
        {
            var resolved = _resolveProvider(preferences, automatic is not null);
            provider = resolved.Provider;
            if (provider is null && resolved.FailureReason != MeetingSummaryFailureReason.None)
            {
                createFailure = resolved.FailureReason;
            }
        }
        else
        {
            provider = (automatic is null ? _createProvider : _createAutomaticProvider)(preferences);
        }

        if (provider is null)
        {
            if (automatic is not null &&
                preferences.SummaryProvider == PolishProvider.EgM &&
                createFailure == MeetingSummaryFailureReason.EgMNotInstalled &&
                _isEgMDownloadingOrActivating?.Invoke() == true)
            {
                return MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Cancelled);
            }

            return MeetingSummaryOutcome.Failed(createFailure);
        }

        if (automatic is not null)
        {
            provider = automatic.Guard(provider, preferences);
        }

        var callWithLine = MeetingCallerFormatter.FormatSummaryCallWithLine(record.CallParties);
        var hasUserTypedTitle = !string.IsNullOrWhiteSpace(record.Title) &&
            (record.HasCustomTitle || !CallAppCatalog.IsDetectedCallTitle(record.Title));

        await using (provider.ConfigureAwait(false))
        {
            PromptCompletionResult completion;
            if (provider is IEgMSummaryProvider egmProvider)
            {
                var egmRequest = new EgMSummaryRequest(
                    Transcript: transcript ?? string.Empty,
                    Notes: notes ?? string.Empty,
                    CreatedAtUtc: record.CreatedAtUtc,
                    CallWithLine: callWithLine,
                    UserName: TrimOrNull(preferences.SummaryUserName),
                    UserContext: TrimOrNull(preferences.SummaryUserContext),
                    SpeakerNames: record.SpeakerNames,
                    CustomVocabularyHint: ResolveCustomVocabularyHint(),
                    LanguageCode: DetectLanguageCode(record, transcript, notes),
                    HasUserTypedTitle: hasUserTypedTitle);

                completion = HoldingLocalTurn.Value
                    ? await egmProvider.SummarizeAsync(egmRequest, callTransport: null, cancellationToken)
                        .ConfigureAwait(false)
                    : await RunWithLocalTurnAsync(
                        waitsForTurn,
                        () => egmProvider.SummarizeAsync(egmRequest, callTransport: null, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
            }
            else
            {
                completion = await RunSummarizeWithChunkFallbackAsync(
                    provider,
                    preferences,
                    Instructions(record),
                    transcript,
                    notes,
                    callWithLine,
                    cancellationToken).ConfigureAwait(false);
            }

            if (!completion.Succeeded || string.IsNullOrWhiteSpace(completion.Content))
            {
                return MeetingSummaryOutcome.Failed(MapFailure(completion), completion.Error);
            }

            var (title, subtitle, body) = MeetingSummaryAnswer.Parse(completion.Content);
            title = MeetingSelfTitle.TitleToUse(title, preferences.SummaryUserName, record);
            if (provider is IEgMSummaryProvider && hasUserTypedTitle)
            {
                title = null;
            }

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
                await KeepSpeakerRevisionAsync(meetingId, record.SpeakerRevision, record.NotesRevision, cancellationToken)
                    .ConfigureAwait(false);
                await _store.ClearSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);
                await _applySummaryHeader(meetingId, title, subtitle, body, cancellationToken).ConfigureAwait(false);
                return MeetingSummaryOutcome.SavedDirectly(body, title);
            }

            var candidate = new MeetingSummaryCandidate(
                existingSummary,
                body,
                title,
                _timeProvider.GetUtcNow(),
                record.SpeakerRevision,
                subtitle,
                record.NotesRevision);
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
        await KeepSpeakerRevisionAsync(meetingId, candidate.SpeakerRevision, candidate.NotesRevision, cancellationToken)
            .ConfigureAwait(false);
        await _store.ClearSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);

        await _applySummaryHeader(
            meetingId,
            candidate.ProposedTitle,
            candidate.ProposedSubtitle,
            candidate.ProposedSummary,
            cancellationToken).ConfigureAwait(false);

        return true;
    }

    public Task KeepCurrentAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default) =>
        _store.ClearSummaryCandidateAsync(meetingId, cancellationToken);

    /// <summary>Which change of the typed names, and of the notes, the saved summary was written from. Ref: #837, #842.</summary>
    private Task<MeetingRecord?> KeepSpeakerRevisionAsync(
        Guid meetingId, int revision, int? notesRevision, CancellationToken cancellationToken) =>
        _store.UpdateAsync(
            meetingId,
            record => record.SummarySpeakerRevision == revision && record.SummaryNotesRevision == notesRevision
                ? null
                : record with { SummarySpeakerRevision = revision, SummaryNotesRevision = notesRevision },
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

    private static MeetingSummaryFailureReason MapFailure(PromptCompletionResult result) => result.Status switch
    {
        PromptCompletionStatus.Unavailable when result.Error?.Code == AppErrorCode.PolishServerOutdated =>
            MeetingSummaryFailureReason.OllamaTooOld,
        PromptCompletionStatus.Unavailable when result.Error?.Code is AppErrorCode.ModelPackUnavailable or AppErrorCode.PolishServerMissing =>
            MeetingSummaryFailureReason.EgMNotInstalled,
        PromptCompletionStatus.Unavailable when result.Error?.Code == AppErrorCode.LowMemory =>
            MeetingSummaryFailureReason.EgMMemoryTooLow,
        PromptCompletionStatus.InputTooLarge => MeetingSummaryFailureReason.InputTooLarge,
        PromptCompletionStatus.OutputTruncated => MeetingSummaryFailureReason.OutputTruncated,
        PromptCompletionStatus.TimedOut => MeetingSummaryFailureReason.TimedOut,
        PromptCompletionStatus.Unavailable => MeetingSummaryFailureReason.ProviderUnavailable,
        PromptCompletionStatus.CredentialMissing => MeetingSummaryFailureReason.CredentialMissing,
        PromptCompletionStatus.Rejected => MeetingSummaryFailureReason.Rejected,
        PromptCompletionStatus.Cancelled => MeetingSummaryFailureReason.Cancelled,
        _ => MeetingSummaryFailureReason.Failed,
    };

    private string? ResolveCustomVocabularyHint()
    {
        var explicitHint = TrimOrNull(_getCustomVocabularyHint?.Invoke());
        if (explicitHint is not null)
        {
            return explicitHint;
        }

        var words = _getCustomWords?.Invoke();
        if (words is null || words.Count == 0)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<string>();
        var charCount = 0;
        foreach (var word in words)
        {
            var preferredCategory = word.Category is WordCategory.Brand
                or WordCategory.Person
                or WordCategory.Acronym
                or WordCategory.Domain;
            if (!preferredCategory && word.Origin != CustomWordOrigin.User)
            {
                continue;
            }

            var canonical = word.Replacement.Trim();
            if (canonical.Length < 2 || !seen.Add(canonical))
            {
                continue;
            }

            var added = picked.Count == 0 ? canonical.Length : canonical.Length + 2;
            if (charCount + added > 280 || picked.Count >= 35)
            {
                break;
            }

            picked.Add(canonical);
            charCount += added;
        }

        return picked.Count == 0 ? null : string.Join(", ", picked);
    }

    private static string? DetectLanguageCode(MeetingRecord record, string? transcript, string? notes)
    {
        var sampleSource = !string.IsNullOrWhiteSpace(transcript) ? transcript : notes;
        if (!string.IsNullOrWhiteSpace(sampleSource))
        {
            var slice = sampleSource.Length <= 8_000 ? sampleSource : sampleSource[..8_000];
            var stripped = StripTranscriptMetadataPrefixes(slice);
            var sample = string.IsNullOrWhiteSpace(stripped) ? slice : stripped;
            var identified = LanguageIdentifier.Shared?.IdentifyRaw(sample);
            if (identified is { } match &&
                !string.IsNullOrWhiteSpace(match.Language) &&
                double.IsFinite(match.Confidence) &&
                match.Confidence >= LanguageIdentifier.HybridAgreementThreshold)
            {
                return match.Language;
            }
        }

        var explicitCode = TrimOrNull(record.TranscriptLanguageCode);
        return explicitCode is not null &&
               !string.Equals(explicitCode, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase)
            ? explicitCode
            : null;
    }

    private static string StripTranscriptMetadataPrefixes(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder(text.Length);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            line = LeadingClockPrefixRegex().Replace(line, string.Empty).TrimStart();
            line = LeadingSpeakerPrefixRegex().Replace(line, string.Empty).TrimStart();
            if (line.Length > 0)
            {
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(line);
            }
        }

        return sb.ToString();
    }

    private static string? TrimOrNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    [GeneratedRegex(@"^\[\d{1,3}:\d{2}(?::\d{2})?\]\s*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingClockPrefixRegex();

    [GeneratedRegex(@"^[^:\n]{1,64}:\s*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingSpeakerPrefixRegex();
}
