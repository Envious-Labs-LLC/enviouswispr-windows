using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Copy and button labels for confirming removal of a saved cloud AI Polish API key.</summary>
public static class ProviderKeyRemovalCopy
{
    public static string RemoveKeyButtonText => Loc.T("Remove key...");
    public static string ConfirmButtonText => Loc.T("Remove key");
    public static string CancelButtonText => Loc.T("Cancel");

    /// <summary>Confirmation dialog title naming the active cloud provider.</summary>
    public static string ConfirmTitle(PolishProvider provider) =>
        Loc.Format("Remove saved {0} key?", PolishProviderCopy.DisplayName(provider));

    /// <summary>
    /// Confirmation dialog body naming the provider and the features that will stop using it.
    /// For OpenAI, explicitly reassures the user that an active ChatGPT sign-in remains intact.
    /// </summary>
    public static string ConfirmMessage(PolishProvider provider)
    {
        var providerName = PolishProviderCopy.DisplayName(provider);
        // Two whole sentences: a translation cannot be built from pieces.
        return provider == PolishProvider.OpenAI
            ? Loc.Format("This removes your saved {0} API key from Windows Credential Manager. Dictation AI Polish, Transcribe a File polish, and meeting summaries will stop using {0} until you save another key or switch providers. Settings, history, dictionary entries, and snippets are not affected. Your ChatGPT sign-in stays active.", providerName)
            : Loc.Format("This removes your saved {0} API key from Windows Credential Manager. Dictation AI Polish, Transcribe a File polish, and meeting summaries will stop using {0} until you save another key or switch providers. Settings, history, dictionary entries, and snippets are not affected.", providerName);
    }
}
