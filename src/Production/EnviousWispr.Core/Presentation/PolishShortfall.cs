using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Presentation;

/// <summary>Polish or translation was asked for and did not happen: what the pill says about it. Ref: #652.</summary>
/// <remarks>
/// THE MAC'S SENTENCES (`PolishFailureReason.composedMessage` in its forms that name no paste, the headline says
/// that already, and `translationFailureText`).
/// </remarks>
public sealed record PolishShortfall(string Headline, string? Reason = null, bool SettingsCanHelp = false)
{
    public static string Unpolished => Loc.T("Pasted without AI polish.");

    public static string Untranslated => Loc.T("Couldn’t translate. Your original-language text was kept.");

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
                (Loc.Format("AI polish skipped: no {0} API key set yet. Add one in Settings.", name), true),
            AppErrorCode.PolishApiKeyRejected => ollama
                ? (Loc.T("AI polish failed: Ollama isn't signed in. Run ollama signin in Terminal, then try again."), false)
                : (Loc.Format("AI polish failed: {0} rejected your API key. Check or replace it in Settings.", name), true),
            AppErrorCode.PolishAccessDenied => ollama
                ? (Loc.T("AI polish failed: that Ollama model requires a subscription. Pick another model or check your Ollama plan."), true)
                : (Loc.Format("AI polish failed: {0} denied access. Check your provider billing, API access, region, or selected model.", name), true),
            AppErrorCode.PolishQuotaExceeded =>
                (Loc.Format("AI polish failed: your {0} account is out of credits. Check your provider billing.", name), true),
            AppErrorCode.PolishRateLimited => ollama
                ? (Loc.T("AI polish failed: Ollama hit a rate or quota limit. Wait a moment, or check your Ollama billing if it keeps happening."), false)
                : (Loc.Format("AI polish failed: too many requests to {0} right now. It should work again in a moment.", name), false),
            AppErrorCode.PolishModelUnavailable => ollama
                ? (Loc.T("AI polish failed: that Ollama model isn't downloaded yet. Pull it in Ollama or pick another in Settings."), true)
                : (Loc.Format("AI polish failed: the selected {0} model isn't available. Pick another in Settings.", name), true),
            AppErrorCode.PolishInputTooLarge =>
                (Loc.T("AI polish skipped: this dictation is too long for the selected model. Try a shorter one or a larger model in Settings."), true),
            AppErrorCode.PolishContentBlocked => (Loc.Format("AI polish failed: {0} blocked this text.", name), false),
            AppErrorCode.PolishProviderUnavailable => ollama
                ? (Loc.T("AI polish failed: Ollama isn't reachable. Start Ollama and try again."), false)
                : (Loc.Format("AI polish failed: couldn't reach {0}. Check your internet connection, VPN, or proxy.", name), false),
            AppErrorCode.PolishProviderServerError =>
                (Loc.Format("AI polish failed: {0} is having problems right now. Try again shortly.", name), false),
            AppErrorCode.PolishBadRequest when !ollama =>
                (Loc.Format("AI polish failed: {0} rejected the request. Pick another model in Settings.", name), true),
            AppErrorCode.PolishBadRequest or AppErrorCode.PolishEndpointInvalid or AppErrorCode.PolishRemoteModelDisallowed =>
                (Loc.T("AI polish failed: a configuration problem stopped it."), true),
            AppErrorCode.PolishEmptyResponse => (Loc.Format("AI polish failed: {0} returned no polished text. Try again.", name), false),
            AppErrorCode.PolishOutputTruncated =>
                (Loc.Format("AI polish failed: {0} ended the response before AI polish finished. Try a shorter dictation or another model.", name), true),
            AppErrorCode.PolishTimedOut => (Loc.Format("AI polish skipped: {0} did not answer in time.", name), false),
            AppErrorCode.PolishChatGptPlanAuthDenied => (Loc.T("AI polish skipped: sign in with ChatGPT in Settings."), true),
            AppErrorCode.PolishChatGptPlanSessionExpired =>
                (Loc.T("AI polish skipped: you were signed out of ChatGPT. Sign in again in Settings."), true),
            AppErrorCode.PolishChatGptPlanLimitReached => (Loc.T("AI polish skipped: your ChatGPT plan limit is reached."), false),
            AppErrorCode.PolishChatGptPlanNotEligible or AppErrorCode.PolishChatGptPlanUseDisabled =>
                (Loc.T("AI polish skipped: this ChatGPT account can't use its plan here."), true),
            _ => (Loc.T("AI polish failed: an unexpected error stopped it."), false),
        };
    }
}
