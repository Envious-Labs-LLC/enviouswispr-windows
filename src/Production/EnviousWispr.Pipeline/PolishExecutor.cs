using System.Diagnostics;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Pipeline;

/// <summary>Which polish provider is in force and how it is hosted.</summary>
/// <param name="Provider">The provider to ask.</param>
/// <param name="UsesLocalRuntime">True when the provider runs on this machine and must hold a runtime resource.</param>
/// <param name="Resource">The resource a local provider needs - CPU or the accelerator.</param>
public sealed record PolishSetup(
    IPolishProvider Provider,
    bool UsesLocalRuntime,
    RuntimeResourceKind Resource,
    string? ModelId = null,
    // S1-mini's tone, structure and context, read with the choice itself (#841). Other models ignore it.
    S1ControlSettings? S1Control = null);

/// <summary>The content-free lines a polish attempt writes, owned by whoever owns the log.</summary>
public interface IPolishAttemptEffects
{
    void RecordPolishStarted(string providerId);

    void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds);
}

/// <summary>Result of running a polish attempt paired with its <see cref="PolishOutputGuard"/> review.</summary>
/// <param name="Attempt">The underlying provider attempt, or null when no provider or input was eligible.</param>
/// <param name="Review">The guard review; on any refusal or unavailable attempt, <see cref="PolishOutputReview.Text"/> preserves the deterministic input.</param>
public sealed record PolishGuardedResult(
    PolishResult? Attempt,
    PolishOutputReview Review)
{
    /// <summary>True when the provider polished the text and the guard accepted it.</summary>
    public bool WasPolished => Attempt is { Status: PolishAttemptStatus.Polished } && Review.Accepted;

    /// <summary>The safe text to use downstream: accepted polished text or deterministic fallback input.</summary>
    public string Text => Review.Text;
}

/// <summary>One request holding several sections: the attempt, and each section's review when the reply mapped.</summary>
public sealed record PolishSectionsResult(PolishResult Attempt, IReadOnlyList<PolishOutputReview>? Reviews);

/// <summary>
/// One polish attempt: the provider is asked, and a local provider is asked only while it holds its
/// runtime resource, so it never competes with final transcription for the same processor or card.
/// </summary>
/// <remarks>
/// POLISH IS A LIMB. Nothing here can lose the words: a provider that is busy, absent or refused
/// returns the input with a status that says so, and the caller carries on with the deterministic
/// text it already had. The two-second wait for the resource is the same one the shell always used.
/// </remarks>
public sealed class PolishExecutor
{
    private static readonly TimeSpan ResourceWait = TimeSpan.FromSeconds(2);
    private readonly IRuntimeResourceAdmission _admission;
    private readonly IPolishAttemptEffects _effects;
    private readonly Func<IReadOnlyList<CustomWordEntry>> _currentCustomWords;

    /// <param name="admission">Who hands out the runtime resource a local provider needs.</param>
    /// <param name="effects">Who writes the attempt's log lines.</param>
    /// <param name="currentCustomWords">
    /// The person's words AS THEY ARE at the moment the provider is asked - not as they were when the
    /// recording ended. A word taught or removed while transcription was running reaches the very
    /// next polish, which is what the shell always did by reading its settings at the call.
    /// </param>
    public PolishExecutor(
        IRuntimeResourceAdmission admission,
        IPolishAttemptEffects effects,
        Func<IReadOnlyList<CustomWordEntry>> currentCustomWords)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(currentCustomWords);
        _admission = admission;
        _effects = effects;
        _currentCustomWords = currentCustomWords;
    }

    /// <summary>Returns null when there is no provider or nothing to polish; otherwise the attempt's result.</summary>
    public Task<PolishResult?> TryPolishAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        CancellationToken cancellationToken) =>
        TryPolishAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName: null,
            recognitionLanguage: null,
            allowFastPolish: false,
            translationTarget: null,
            cancellationToken);

    /// <summary>Returns null when there is no provider or nothing to polish; otherwise the attempt's result.</summary>
    public Task<PolishResult?> TryPolishAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        CancellationToken cancellationToken) =>
        TryPolishAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish: false,
            translationTarget: null,
            cancellationToken);

    /// <summary>Returns null when there is no provider or nothing to polish; otherwise the attempt's result.</summary>
    public Task<PolishResult?> TryPolishAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        bool allowFastPolish,
        CancellationToken cancellationToken) =>
        TryPolishAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish,
            translationTarget: null,
            cancellationToken);

    /// <summary>Returns null when there is no provider or nothing to polish; otherwise the attempt's result.</summary>
    public Task<PolishResult?> TryPolishAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken) =>
        TryPolishAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish: false,
            translationTarget,
            cancellationToken);

    /// <summary>Returns null when there is no provider or nothing to polish; otherwise the attempt's result.</summary>
    public async Task<PolishResult?> TryPolishAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        bool allowFastPolish,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken)
    {
        var execution = await ExecutePolishCoreAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish,
            translationTarget,
            cancellationToken).ConfigureAwait(false);
        return execution?.Attempt;
    }

    /// <summary>
    /// Runs AI polish and evaluates <see cref="PolishOutputGuard"/> using the full translation and
    /// source-language context, always preserving <paramref name="input"/> on refusal or fallback.
    /// </summary>
    public Task<PolishGuardedResult> TryPolishGuardedAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        CancellationToken cancellationToken) =>
        TryPolishGuardedAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName: null,
            recognitionLanguage: null,
            allowFastPolish: false,
            translationTarget: null,
            cancellationToken);

    /// <summary>
    /// Runs AI polish and evaluates <see cref="PolishOutputGuard"/> using the full translation and
    /// source-language context, always preserving <paramref name="input"/> on refusal or fallback.
    /// </summary>
    public Task<PolishGuardedResult> TryPolishGuardedAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        CancellationToken cancellationToken) =>
        TryPolishGuardedAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish: false,
            translationTarget: null,
            cancellationToken);

    /// <summary>
    /// Runs AI polish and evaluates <see cref="PolishOutputGuard"/> using the full translation and
    /// source-language context, always preserving <paramref name="input"/> on refusal or fallback.
    /// </summary>
    public async Task<PolishGuardedResult> TryPolishGuardedAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        bool allowFastPolish,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var execution = await ExecutePolishCoreAsync(
            setup,
            input,
            detectedLanguage,
            targetAppName,
            recognitionLanguage,
            allowFastPolish,
            translationTarget,
            cancellationToken).ConfigureAwait(false);
        return execution ?? new PolishGuardedResult(
            null,
            new PolishOutputReview(PolishOutputVerdict.Accepted, input.Text));
    }

    /// <summary>
    /// Several sections in one request to a service off this PC (#836). Each section is reviewed by the guard on
    /// its own; a reply that does not hold exactly the sections sent is a failed attempt.
    /// </summary>
    public async Task<PolishSectionsResult> TryPolishSectionsAsync(
        PolishSetup setup,
        IReadOnlyList<string> sections,
        DictationSessionId sessionId,
        string? detectedLanguage,
        string? recognitionLanguage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(sections);
        if (setup.UsesLocalRuntime)
        {
            throw new ArgumentException("A model on this PC is asked one section at a time.", nameof(setup));
        }

        using var dictation = DictationScope.Begin(sessionId.Value);
        var provider = setup.Provider;
        var envelope = new ProcessedText(sessionId, SectionEnvelope.Wrap(sections));
        _effects.RecordPolishStarted(provider.ProviderId);
        var timer = Stopwatch.StartNew();
        var result = await provider.TryPolishAsync(
            Request(envelope, detectedLanguage, null, recognitionLanguage, allowFastPolish: false, null, setup.S1Control) with
            {
                SectionCount = sections.Count,
            },
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<PolishOutputReview>? reviews = null;
        if (!result.UsedFallback && result.Status is PolishAttemptStatus.Polished or PolishAttemptStatus.Unchanged)
        {
            if (SectionEnvelope.Unwrap(result.Output.Text, sections.Count) is { } cleaned)
            {
                var context = BuildGuardContext(detectedLanguage, recognitionLanguage, null, provider, result);
                reviews = [.. sections.Select((section, index) => ReviewResult(
                    new ProcessedText(sessionId, section),
                    result with
                    {
                        Output = new ProcessedText(sessionId, cleaned[index]),
                        Status = PolishAttemptStatus.Polished,
                    },
                    context))];
            }
            else
            {
                result = new PolishResult(
                    envelope,
                    PolishAttemptStatus.Failed,
                    new AppError(AppErrorCode.PolishFailed, AppErrorStage.CloudPolish, CanRetry: false),
                    timer.ElapsedMilliseconds);
            }
        }

        timer.Stop();
        _effects.RecordPolishFinished(provider.ProviderId, result, usedLocalRuntime: false, timer.ElapsedMilliseconds);
        return new PolishSectionsResult(result, reviews);
    }

    /// <summary>Builds the explicit <see cref="PolishGuardContext"/> for a polish attempt.</summary>
    public static PolishGuardContext BuildGuardContext(
        string? detectedLanguage,
        string? recognitionLanguage,
        DictationTranslationTarget? translationTarget,
        IPolishProvider? provider = null,
        PolishResult? result = null)
    {
        var translationRequested =
            translationTarget is not null &&
            (result?.WasTranslated ?? provider?.SupportsTranslation ?? true);
        var sourceLanguageHint =
            NormalizeLanguageHint(detectedLanguage) ?? NormalizeLanguageHint(recognitionLanguage);
        return new PolishGuardContext(
            IsTranslationRequested: translationRequested,
            SourceLanguageHint: sourceLanguageHint,
            InferQuestionFromOpening: !translationRequested);
    }

    /// <summary>Reviews a completed <see cref="PolishResult"/> with <see cref="PolishGuardContext"/>, preserving <paramref name="input"/> on refusal or fallback.</summary>
    public static PolishOutputReview ReviewResult(
        ProcessedText input,
        PolishResult? result,
        PolishGuardContext context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        if (result is null || result.UsedFallback || result.Status == PolishAttemptStatus.Unchanged)
        {
            return new PolishOutputReview(PolishOutputVerdict.Accepted, input.Text);
        }

        var review = PolishOutputGuard.Review(input.Text, result.Output.Text, context);

        // HERE BECAUSE EVERY ROUTE AND PROVIDER PASSES: live, Re-polish, files and Transcribe again. Ref: #804, #818.
        if (!review.Accepted)
        {
            return review;
        }

        var text = UnsaidCurrencySigns.Remove(input.Text, review.Text, context.SourceLanguageHint);
        return review with { Text = CapitalAfterGreeting(text, context) };
    }

    private static string CapitalAfterGreeting(string polished, PolishGuardContext context)
    {
        if (!polished.Contains('\n', StringComparison.Ordinal))
        {
            return polished;
        }

        // A translation is in another language than the take, so there the written words decide. UNSURE LEAVES THE
        // TEXT: "Hi Tom, alles klar" must not be read as English.
        var code = (context.IsTranslationRequested ? null : context.SourceLanguageHint) ??
            LanguageIdentifier.Shared?.IdentifyHybrid(polished).AcceptedLanguage;
        return EmailEnvelope.TryLanguage(code, out var language)
            ? EmailEnvelope.CapitalizeAfterGreeting(polished, language)
            : polished;
    }

    private async Task<PolishGuardedResult?> ExecutePolishCoreAsync(
        PolishSetup? setup,
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        bool allowFastPolish,
        DictationTranslationTarget? translationTarget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (setup is null || string.IsNullOrWhiteSpace(input.Text))
        {
            return null;
        }

        var provider = setup.Provider;
        _effects.RecordPolishStarted(provider.ProviderId);
        var timer = Stopwatch.StartNew();
        PolishResult result;
        if (!setup.UsesLocalRuntime)
        {
            result = await provider.TryPolishAsync(
                Request(input, detectedLanguage, targetAppName, recognitionLanguage, allowFastPolish, translationTarget, setup.S1Control),
                cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var acquired = await _admission.AcquireAsync(
                setup.Resource,
                RuntimeWorkloadKind.LocalPolish,
                ResourceWait,
                cancellationToken).ConfigureAwait(false);
            if (!acquired.Succeeded || acquired.Lease is null)
            {
                timer.Stop();
                result = new PolishResult(
                    input,
                    PolishAttemptStatus.Unavailable,
                    acquired.Error ?? new AppError(
                        AppErrorCode.RuntimeResourceBusy,
                        AppErrorStage.RuntimeResource,
                        CanRetry: true),
                    timer.ElapsedMilliseconds);
            }
            else
            {
                await using (acquired.Lease.ConfigureAwait(false))
                {
                    // BUILT INSIDE THE LEASE, NOT BEFORE THE WAIT. The vocabulary is read at the last
                    // moment, and a refused admission never pays for scanning the dictionary.
                    result = await provider.TryPolishAsync(
                        Request(input, detectedLanguage, targetAppName, recognitionLanguage, allowFastPolish, translationTarget, setup.S1Control),
                        cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        timer.Stop();

        var guardContext = BuildGuardContext(
            detectedLanguage,
            recognitionLanguage,
            translationTarget,
            provider,
            result);
        var review = ReviewResult(input, result, guardContext);
        var guardedAttempt = result;

        if (!result.UsedFallback && result.Status == PolishAttemptStatus.Polished)
        {
            if (review.Accepted)
            {
                if (!string.Equals(review.Text, result.Output.Text, StringComparison.Ordinal))
                {
                    guardedAttempt = result with { Output = input with { Text = review.Text } };
                }
            }
            else
            {
                guardedAttempt = new PolishResult(
                    input,
                    PolishAttemptStatus.Failed,
                    new AppError(
                        AppErrorCode.PolishFailed,
                        setup.UsesLocalRuntime ? AppErrorStage.LocalPolish : AppErrorStage.CloudPolish,
                        CanRetry: false),
                    timer.ElapsedMilliseconds,
                    WasTranslated: false);
            }
        }

        _effects.RecordPolishFinished(
            provider.ProviderId,
            review.Accepted ? guardedAttempt : result,
            setup.UsesLocalRuntime,
            timer.ElapsedMilliseconds);
        return new PolishGuardedResult(guardedAttempt, review);
    }

    private static string? NormalizeLanguageHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "automatic", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    private PolishRequest Request(
        ProcessedText input,
        string? detectedLanguage,
        string? targetAppName,
        string? recognitionLanguage,
        bool allowFastPolish,
        DictationTranslationTarget? translationTarget,
        S1ControlSettings? s1Control) => new(
        input,
        detectedLanguage,
        PolishVocabulary.Eligible(input.Text, _currentCustomWords()),
        targetAppName,
        recognitionLanguage,
        allowFastPolish,
        translationTarget,
        NameLanguage: WordsAreIn(input.Text, detectedLanguage, recognitionLanguage),
        S1Control: s1Control);

    // UNSURE IS NOT YES. A short line can lose its name; the model keeps such a line's language without it.
    // EG-1 names the detected language and Ollama the locked one, so the words have to be in both.
    private static bool WordsAreIn(string words, string? detected, string? locked)
    {
        var found = SeamCasingPolicies.NormalizeBaseCode(
            LanguageIdentifier.Shared?.IdentifyHybrid(words).AcceptedLanguage);
        return found is not null &&
            found == SeamCasingPolicies.NormalizeBaseCode(detected ?? locked) &&
            (locked is null || locked == LanguageCatalog.AutomaticCode ||
                found == SeamCasingPolicies.NormalizeBaseCode(locked));
    }
}
