using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Copy and button labels for confirming removal of a saved cloud AI Polish API key.</summary>
public static class ProviderKeyRemovalCopy
{
    public const string RemoveKeyButtonText = "Remove key...";
    public const string ConfirmButtonText = "Remove key";
    public const string CancelButtonText = "Cancel";

    /// <summary>Confirmation dialog title naming the active cloud provider.</summary>
    public static string ConfirmTitle(PolishProvider provider) =>
        $"Remove saved {PolishProviderCopy.DisplayName(provider)} key?";

    /// <summary>
    /// Confirmation dialog body naming the provider and the features that will stop using it.
    /// For OpenAI, explicitly reassures the user that an active ChatGPT sign-in remains intact.
    /// </summary>
    public static string ConfirmMessage(PolishProvider provider)
    {
        var providerName = PolishProviderCopy.DisplayName(provider);
        var message =
            $"This removes your saved {providerName} API key from Windows Credential Manager. "
            + $"Dictation AI Polish, Transcribe a File polish, and meeting summaries will stop using {providerName} until you save another key or switch providers. "
            + "Settings, history, dictionary entries, and snippets are not affected.";
        return provider == PolishProvider.OpenAI
            ? message + " Your ChatGPT sign-in stays active."
            : message;
    }
}
