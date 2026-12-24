using EnviousWispr.Core.Dictation;

namespace EnviousWispr.Core.Presentation;

/// <summary>Where a take's words ended up, said once from the delivery itself.</summary>
public enum DeliveryLanding
{
    /// <summary>The words went into the window the take was started in.</summary>
    Landed,

    /// <summary>The words are on the clipboard: a copy the person asked for, or a paste refused and kept there.</summary>
    Clipboard,

    /// <summary>The words reached neither the window nor the clipboard; they are held for the person.</summary>
    Failed,
}

/// <summary>What the window is told about one delivery: the sentence to show, and where the words went.</summary>
/// <remarks>
/// WHERE THE WORDS WENT IS READ FROM THE DELIVERY, NEVER FROM THE PILL. Onboarding and the language
/// offer used to ask whether the status was a Success pill; once a landed paste stopped raising a
/// pill, that question would have read every good take as a failure. The delivery is the truth both
/// of them need, so it travels beside the sentence.
///
/// THE SENTENCE IS A METHOD, NOT A PROPERTY, so the status gate (EW0003) can verify it: it is built
/// here by <see cref="DeliveryStatusReport.For"/>, which names its pill through a factory.
/// </remarks>
public sealed class DeliveryReport
{
    private readonly DeliveryResult _result;
    private readonly bool _polishFailed;

    private DeliveryReport(
        DeliveryResult result,
        DeliveryLanding landing,
        bool invitesLanguageOffer,
        bool polishFailed,
        double? detectedLanguageConfidence = null,
        double? detectedLanguageMargin = null)
    {
        _result = result;
        _polishFailed = polishFailed;
        Landing = landing;
        InvitesLanguageOffer = invitesLanguageOffer;
        DetectedLanguageConfidence = detectedLanguageConfidence;
        DetectedLanguageMargin = detectedLanguageMargin;
    }

    /// <summary>Where the words ended up.</summary>
    public DeliveryLanding Landing { get; }

    /// <summary>
    /// The words landed cleanly enough that a question about the language is not crowding out news
    /// the person needs: delivered, and the clipboard is not in doubt.
    /// </summary>
    public bool InvitesLanguageOffer { get; }

    /// <summary>Optional probability of the take's language check in [0, 1].</summary>
    public double? DetectedLanguageConfidence { get; }

    /// <summary>Optional top-vs-runner-up LID probability margin in [0, 1].</summary>
    public double? DetectedLanguageMargin { get; }

    /// <summary>True when delivery fell back to copy-only because the foreground app is a remote desktop or VM viewer.</summary>
    public bool IsRemoteDesktopCopyOnly =>
        _result.ClipboardFallback && _result.RefusalReason == TextDeliveryRefusalReason.RemoteDesktopTarget;

    /// <summary>Friendly remote desktop client name for once-per-launch discovery when copy-only fired.</summary>
    public string? RemoteDesktopAppName => IsRemoteDesktopCopyOnly ? _result.RemoteDesktopAppName : null;

    /// <summary>The report for one delivery.</summary>
    public static DeliveryReport For(
        DeliveryResult result,
        double? detectedLanguageConfidence = null,
        double? detectedLanguageMargin = null,
        bool polishFailed = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        var landing = result switch
        {
            { Delivered: true, Route: TextDeliveryRoute.ClipboardOnly } => DeliveryLanding.Clipboard,
            { Delivered: true } => DeliveryLanding.Landed,
            { ClipboardFallback: true } => DeliveryLanding.Clipboard,
            _ => DeliveryLanding.Failed,
        };
        return new DeliveryReport(
            result,
            landing,
            // A take that lost its polish keeps its own sentence; a language question does not take its place.
            invitesLanguageOffer: result is { Delivered: true, ClipboardUncertain: false } && !polishFailed,
            polishFailed,
            detectedLanguageConfidence,
            detectedLanguageMargin);
    }

    /// <summary>The sentence for the status line, and the pill when one is due.</summary>
    public DictationStatus Status() => DeliveryStatusReport.For(_result, _polishFailed);

    /// <summary>The sentence a suggestion pill carries when it takes this delivery's place.</summary>
    /// <remarks>
    /// THE SUGGESTION CARRIES THE DELIVERY'S SENTENCE ONLY WHEN THAT SENTENCE HAD A PILL OF ITS OWN.
    /// Somebody who asked for the clipboard was going to be told "Copied to your clipboard", and a
    /// question about languages in its place would leave them believing the words were inserted. A
    /// landed paste had no pill to replace, so the question stands alone rather than opening with
    /// "Pasted safely." in front of it.
    /// </remarks>
    public string SuggestionText(string question)
    {
        var status = Status();
        return status.State == DictationOverlayState.Hidden || string.IsNullOrWhiteSpace(status.Text)
            ? question
            : $"{status.Text}. {question}";
    }
}
