using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Presentation;

/// <summary>Polish or translation was asked for and did not happen: what the pill says about it. Ref: #652.</summary>
/// <remarks>
/// THE MAC'S SENTENCES (`PolishFailureReason.composedMessage` in its forms that name no paste, the headline says
/// that already, and `translationFailureText`).
/// </remarks>
public sealed record PolishShortfall(string Headline, string? Reason = null, bool SettingsCanHelp = false)
{
    public const string Unpolished = "Pasted without AI polish.";

    public const string Untranslated = "Couldn’t translate. Your original-language text was kept.";

    /// <summary>Why a cloud or Ollama polish did not happen, and whether Settings holds the way out.</summary>
    public static (string Reason, bool SettingsCanHelp) Cause(string providerId, AppErrorCode code)
    {
        var ollama = providerId == "ollama";
        var name = providerId switch
        {
            "openai" => "OpenAI",
            "gemini" => "Gemini",
            "anthropic" => "Claude",
            _ => "Ollama",
        };
        return code switch
        {
            AppErrorCode.PolishCredentialMissing or AppErrorCode.PolishCredentialUnreadable =>
                ($"AI polish skipped: no {name} API key set yet. Add one in Settings.", true),
            AppErrorCode.PolishApiKeyRejected => ollama
                ? ("AI polish failed: Ollama isn't signed in. Run ollama signin in Terminal, then try again.", false)
                : ($"AI polish failed: {name} rejected your API key. Check or replace it in Settings.", true),
            AppErrorCode.PolishAccessDenied => ollama
                ? ("AI polish failed: that Ollama model requires a subscription. Pick another model or check your Ollama plan.", true)
                : ($"AI polish failed: {name} denied access. Check your provider billing, API access, region, or selected model.", true),
            AppErrorCode.PolishQuotaExceeded =>
                ($"AI polish failed: your {name} account is out of credits. Check your provider billing.", true),
            AppErrorCode.PolishRateLimited => ollama
                ? ("AI polish failed: Ollama hit a rate or quota limit. Wait a moment, or check your Ollama billing if it keeps happening.", false)
                : ($"AI polish failed: too many requests to {name} right now. It should work again in a moment.", false),
            AppErrorCode.PolishModelUnavailable => ollama
                ? ("AI polish failed: that Ollama model isn't downloaded yet. Pull it in Ollama or pick another in Settings.", true)
                : ($"AI polish failed: the selected {name} model isn't available. Pick another in Settings.", true),
            AppErrorCode.PolishInputTooLarge =>
                ("AI polish skipped: this dictation is too long for the selected model. Try a shorter one or a larger model in Settings.", true),
            AppErrorCode.PolishContentBlocked => ($"AI polish failed: {name} blocked this text.", false),
            AppErrorCode.PolishProviderUnavailable => ollama
                ? ("AI polish failed: Ollama isn't reachable. Start Ollama and try again.", false)
                : ($"AI polish failed: couldn't reach {name}. Check your internet connection, VPN, or proxy.", false),
            AppErrorCode.PolishProviderServerError =>
                ($"AI polish failed: {name} is having problems right now. Try again shortly.", false),
            AppErrorCode.PolishBadRequest when !ollama =>
                ($"AI polish failed: {name} rejected the request. Pick another model in Settings.", true),
            AppErrorCode.PolishBadRequest or AppErrorCode.PolishEndpointInvalid or AppErrorCode.PolishRemoteModelDisallowed =>
                ("AI polish failed: a configuration problem stopped it.", true),
            AppErrorCode.PolishEmptyResponse => ($"AI polish failed: {name} returned no polished text. Try again.", false),
            AppErrorCode.PolishOutputTruncated =>
                ($"AI polish failed: {name} ended the response before AI polish finished. Try a shorter dictation or another model.", true),
            AppErrorCode.PolishTimedOut => ($"AI polish skipped: {name} did not answer in time.", false),
            AppErrorCode.PolishChatGptPlanAuthDenied => ("AI polish skipped: sign in with ChatGPT in Settings.", true),
            AppErrorCode.PolishChatGptPlanSessionExpired =>
                ("AI polish skipped: you were signed out of ChatGPT. Sign in again in Settings.", true),
            AppErrorCode.PolishChatGptPlanLimitReached => ("AI polish skipped: your ChatGPT plan limit is reached.", false),
            AppErrorCode.PolishChatGptPlanNotEligible or AppErrorCode.PolishChatGptPlanUseDisabled =>
                ("AI polish skipped: this ChatGPT account can't use its plan here.", true),
            _ => ("AI polish failed: an unexpected error stopped it.", false),
        };
    }
}
