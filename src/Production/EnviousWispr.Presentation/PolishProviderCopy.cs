using System.Globalization;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Every sentence and label the provider key page picks from its state, in one place.</summary>
/// <remarks>
/// <para>
/// THE WINDOW KEEPS THE CONTROLS; THIS KEEPS THE WORDS. Every method here reads a provider and says
/// what that means out loud, and none of them can reach a text box, a credential store, or a session.
/// That is the point of moving them: a sentence about a rejected API key was untestable while it lived
/// in a WinUI partial, so nothing could prove the nine model-discovery answers stayed nine different
/// answers. Now a test can walk every branch without a window, and the window's job is reduced to
/// reading its controls and handing the result to a label.
/// </para>
/// <para>
/// NOTHING HERE INVENTS A PRIVACY PROMISE. The sentences already said that a local model stays on this
/// PC and that listing models sends no transcript; they moved, they did not grow.
/// </para>
/// </remarks>
public static class PolishProviderCopy
{
    /// <summary>The provider's name as the key page spells it.</summary>
    /// <remarks>
    /// <para>
    /// THIS IS ONE OF THREE SPELLINGS AND IT IS NOT A DUPLICATE OF THE OTHERS. The key page calls
    /// Anthropic "Anthropic" and no provider "None"; <c>SetupLeaveGuard.FormatProviderName</c> says
    /// "Claude" and "Off"; <c>TrayMenuPresentation.FormatStatusHeader</c> says "AI Polish Off". Each
    /// was written for the sentence around it, so they are kept apart on purpose. Folding them into
    /// one helper would be a tidier codebase and would silently change words a person already reads.
    /// </para>
    /// <para>
    /// The fallback is the enum's own name rather than a copy table, so a provider added later is
    /// named rather than shown as blank.
    /// </para>
    /// </remarks>
    public static string DisplayName(PolishProvider provider) => provider switch
    {
        PolishProvider.EgOne => "EG-1",
        PolishProvider.S1Mini => "S1-mini",
        PolishProvider.OpenAI => "OpenAI",
        PolishProvider.Anthropic => "Anthropic",
        PolishProvider.Gemini => "Gemini",
        _ => provider.ToString(),
    };

    /// <summary>Under the model row when the remembered model is not in the list any more (the Mac's words).</summary>
    public static string ModelNoLongerAvailable(string modelName) =>
        $"{modelName} is no longer available with your key. Choose another.";

    /// <summary>The words for what a model discovery came back with.</summary>
    /// <remarks>
    /// <para>
    /// NINE OUTCOMES, NINE DIFFERENT THINGS TO DO ABOUT THEM. "No models" after a good key means the
    /// provider has nothing compatible; "no models" is not that. A rejected key says to replace the
    /// key; an unreachable provider says to check the connection; Ollama being down says to start
    /// Ollama. Collapsing any two of them would send the person to fix the wrong thing.
    /// </para>
    /// <para>
    /// The count is written in the person's own number format, and one model takes no plural "s".
    /// An unrecognized status throws rather than falling through to a wrong sentence, because a new
    /// outcome that arrives without a sentence here is a gap somebody needs to see, not a message to
    /// guess at.
    /// </para>
    /// </remarks>
    public static string ModelDiscoveryNotice(PolishProvider provider, PolishModelDiscovery discovery) =>
        ModelDiscoveryNotice(provider, OpenAiAuthMode.ApiKey, discovery);

    public static string ModelDiscoveryNotice(
        PolishProvider provider,
        OpenAiAuthMode openAiAuthMode,
        PolishModelDiscovery discovery)
    {
        var count = discovery.ModelIds.Count;
        var plural = count == 1 ? string.Empty : "s";
        if (provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            return discovery.Status switch
            {
                PolishModelDiscoveryStatus.Ready when count > 0 =>
                    $"{count.ToString(CultureInfo.CurrentCulture)} compatible OpenAI model{plural} available on your ChatGPT plan.",
                PolishModelDiscoveryStatus.Ready =>
                    "OpenAI returned no compatible transcript-polish models for your ChatGPT plan.",
                PolishModelDiscoveryStatus.MissingCredential =>
                    "Sign in with ChatGPT to load available models.",
                PolishModelDiscoveryStatus.CredentialUnavailable =>
                    "Your ChatGPT session needs attention before loading models.",
                PolishModelDiscoveryStatus.KeyRejected =>
                    "ChatGPT rejected the active session while listing models. Sign in again and try refreshing.",
                PolishModelDiscoveryStatus.ProviderUnavailable =>
                    "OpenAI model discovery is temporarily unavailable. Check your connection and try again.",
                PolishModelDiscoveryStatus.InvalidResponse =>
                    "OpenAI returned an unrecognized model catalog. Try refreshing again.",
                _ => throw new ArgumentOutOfRangeException(nameof(discovery), discovery.Status, null),
            };
        }

        return discovery.Status switch
        {
            PolishModelDiscoveryStatus.Ready when provider == PolishProvider.Ollama =>
                $"{count.ToString(CultureInfo.CurrentCulture)} Ollama model{plural} available. Local models stay on this PC; hosted models run on Ollama's servers.",
            PolishModelDiscoveryStatus.OllamaNotReady =>
                "Ollama is not ready at this endpoint. Start Ollama or enter another loopback endpoint.",
            PolishModelDiscoveryStatus.Ready when count > 0 =>
                $"{count.ToString(CultureInfo.CurrentCulture)} compatible {DisplayName(provider)} model{plural} available to the stored key. No transcript or generation request was sent.",
            PolishModelDiscoveryStatus.Ready =>
                $"{DisplayName(provider)} returned no compatible transcript-polish models.",
            PolishModelDiscoveryStatus.MissingCredential =>
                "Save your API key to load available models.",
            PolishModelDiscoveryStatus.CredentialUnavailable =>
                "Windows Credential Manager could not provide the stored key. No provider request was sent.",
            PolishModelDiscoveryStatus.KeyRejected =>
                $"{DisplayName(provider)} rejected the stored key while listing models. Replace the key and try again.",
            PolishModelDiscoveryStatus.ListingDenied =>
                $"{DisplayName(provider)} does not let this key list models. AI polish may still work with it.",
            PolishModelDiscoveryStatus.ProviderUnavailable =>
                $"{DisplayName(provider)} model discovery is temporarily unavailable. Check your connection and try again.",
            PolishModelDiscoveryStatus.InvalidResponse =>
                $"{DisplayName(provider)} returned an unrecognized model catalog. Try refreshing again.",
            _ => throw new ArgumentOutOfRangeException(nameof(discovery), discovery.Status, null),
        };
    }

    /// <summary>What the key box says when the chosen provider needs no direct cloud key at all.</summary>
    /// <remarks>
    /// The two local providers are named as running on this PC rather than merely "not a cloud
    /// provider", because the question behind the sentence is whether their models leave the machine,
    /// and for Ollama the honest answer has two halves: local models stay, hosted ones run on
    /// Ollama's servers.
    /// </remarks>
    public static string DirectProviderKeyStatus(PolishProvider provider) => provider switch
    {
        PolishProvider.Ollama => "Ollama runs on this PC and does not use a direct cloud API key here. Local models stay on this PC; hosted models run on Ollama's servers.",
        PolishProvider.EgOne => "EG-1 runs on this PC and does not use a cloud API key.",
        PolishProvider.S1Mini => "S1-mini runs on this PC and does not use a cloud API key.",
        _ => "AI polish is off; no provider key is used.",
    };

    /// <summary>What the key box says about a stored cloud key, and what that means for dictation.</summary>
    /// <remarks>
    /// SAY WHAT IT MEANS FOR THE DICTATION, NOT JUST WHAT IS TRUE OF THE MACHINE. "No key is
    /// stored" is a fact about storage; the thing a person needs to know is that every dictation
    /// will come out unpolished until they add one, and nothing will tell them again at the moment
    /// it happens. macOS carries the same warning for the same reason.
    /// </remarks>
    public static string CloudKeyStatus(PolishProvider provider, ApiKeyReadStatus status) => status switch
    {
        ApiKeyReadStatus.Found =>
            $"{CredentialArticle(provider)} {DisplayName(provider)} key is stored in Windows Credential Manager.",
        ApiKeyReadStatus.Missing =>
            $"No {DisplayName(provider)} key is stored on this PC. Dictation still "
                + "works. Without a key, text is pasted without AI polish.",
        _ => "Windows Credential Manager status is unavailable. No key value was revealed.",
    };

    /// <summary>"A" or "An" for the provider, so the sentence starts the way it is spoken.</summary>
    private static string CredentialArticle(PolishProvider provider) => provider is
        PolishProvider.OpenAI or PolishProvider.Anthropic
            ? "An"
            : "A";
}
