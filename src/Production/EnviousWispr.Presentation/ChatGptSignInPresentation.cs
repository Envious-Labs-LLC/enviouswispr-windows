using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

public sealed record ChatGptSignInUiPhase(
    ChatGptSignInPhaseKind Kind,
    ChatGptSignInFailureKind? FailureKind = null);

public sealed record ChatGptPlanPanelPresentation(
    string StatusBadgeText,
    string StatusChipStyleKey,
    string StatusChipTextStyleKey,
    string PrimaryTitle,
    string SubtitleText,
    bool ShowContinueButton,
    bool ShowUseAnotherAccountButton,
    bool ShowOpenBrowserButton,
    bool ShowCancelSignInButton,
    bool ShowRetryButton,
    bool ShowSignInAgainButton,
    bool ShowManageUsageButton,
    bool ShowSignOutButton,
    bool ShowUseLocalPolishButton,
    bool ShowTurnOnPlanUseButton,
    bool ShowPrivacyBlock,
    bool ShowFirstUseBanner,
    bool ShowRevocationUnconfirmedNotice,
    string PrivacyLineText,
    string PrivacyDetailsText,
    string FirstUseTitleText,
    string FirstUseBodyText,
    string RevocationNoticeText);

public static class ChatGptSignInPresentation
{
    public const string ChatGptPlanCardTitle = "ChatGPT plan";
    public const string ChatGptPlanCardSubtitle = "Use the account you already pay for.";
    public const string ApiKeyCardTitle = "API key";
    public const string ApiKeyCardSubtitle = "Pay OpenAI directly per request.";

    public const string PrivacyLineText =
        "Transcripts go straight from your PC to OpenAI for cleanup. You can revoke access anytime.";

    public const string PrivacyDetailsText =
        "OpenAI gets your dictated text (or the History entry or file you polish), the name of the app you "
        + "dictate into and your language setting. A meeting summary also sends the transcript, your notes, "
        + "the names of the people on the call and your About you entry. EnviousWispr asks OpenAI not to "
        + "store any of it. Audio and your custom word list stay on your PC, and snippet text is hidden "
        + "when you dictate.";

    public const string FirstUseBannerTitle = "About your ChatGPT plan";

    public const string FirstUseBannerBody =
        "Requests still send your dictated text to OpenAI's API. OpenAI applies connected-app usage "
        + "limits under your ChatGPT plan, separate from chat limits on the web.";

    public const string RevocationNoticeText =
        "We signed you out of EnviousWispr, but ChatGPT did not confirm revoking the token on its side. "
        + "You can revoke EnviousWispr in ChatGPT settings.";

    public const string ManageUsageUrl = "https://chatgpt.com/#settings";
    public const string ChatGptSecuritySettingsUrl = "https://chatgpt.com/#settings/Security";

    public static bool IsPlanReady(ChatGptSessionSnapshot? snapshot, bool storageUnreadable) =>
        !storageUnreadable &&
        snapshot is { Status: ChatGptSessionStatus.Ready, Block: null };

    public static ChatGptPlanPanelPresentation DescribePanel(
        ChatGptSessionSnapshot? snapshot,
        ChatGptSignInUiPhase phase,
        bool storageUnreadable,
        bool firstUseNoticeAcknowledged)
    {
        ArgumentNullException.ThrowIfNull(phase);
        var current = snapshot ?? ChatGptSessionSnapshot.Empty;
        var hasReturning = current.ReturningAccount is not null;
        var showRevocation = current.Status == ChatGptSessionStatus.SignedOut &&
            phase.Kind == ChatGptSignInPhaseKind.Idle &&
            current.LastRevocation == ChatGptRevocationResult.Unconfirmed;

        if (phase.Kind == ChatGptSignInPhaseKind.Finishing)
        {
            return Build(
                badgeText: "Signing in",
                chipStyle: "BrandAccentChipStyle",
                chipTextStyle: "BrandAccentChipTextStyle",
                title: "Finishing sign-in...",
                subtitle: "Confirming your ChatGPT session with OpenAI.",
                showPrivacy: true);
        }

        if (phase.Kind == ChatGptSignInPhaseKind.Waiting)
        {
            return Build(
                badgeText: "Waiting",
                chipStyle: "BrandAccentChipStyle",
                chipTextStyle: "BrandAccentChipTextStyle",
                title: "Finish in your browser",
                subtitle: "Complete signing in with ChatGPT in the browser window that opened.",
                showOpenBrowser: true,
                showCancel: true,
                showPrivacy: true);
        }

        if (phase.Kind == ChatGptSignInPhaseKind.DidNotFinish)
        {
            var failure = phase.FailureKind ?? ChatGptSignInFailureKind.UserCancelled;
            var cancelled = failure is ChatGptSignInFailureKind.UserCancelled or ChatGptSignInFailureKind.Cancelled;
            return Build(
                badgeText: cancelled ? "Sign-in cancelled" : "Sign-in incomplete",
                chipStyle: "BrandWarningChipStyle",
                chipTextStyle: "BrandWarningChipTextStyle",
                title: cancelled ? "ChatGPT sign-in cancelled" : "ChatGPT sign-in did not finish",
                subtitle: DescribeFailure(failure),
                showRetry: true,
                showUseAnotherAccount: hasReturning || current.Status == ChatGptSessionStatus.SignedOutByServer,
                showSignOut: current.Status == ChatGptSessionStatus.Ready || storageUnreadable,
                showPrivacy: current.Status != ChatGptSessionStatus.Ready);
        }

        if (storageUnreadable)
        {
            return Build(
                badgeText: "Session unreadable",
                chipStyle: "BrandWarningChipStyle",
                chipTextStyle: "BrandWarningChipTextStyle",
                title: "Saved ChatGPT sign-in could not be read",
                subtitle: "Sign out to clear the unreadable session file on this PC, then sign in again.",
                showSignOut: true);
        }

        if (current.Status == ChatGptSessionStatus.SignedOutByServer)
        {
            var accountHint = string.IsNullOrWhiteSpace(current.Email)
                ? "OpenAI signed you out. Sign in again to keep using your ChatGPT plan."
                : $"OpenAI signed out {current.Email}. Sign in again to keep using your ChatGPT plan.";
            return Build(
                badgeText: "Signed out",
                chipStyle: "BrandWarningChipStyle",
                chipTextStyle: "BrandWarningChipTextStyle",
                title: "Sign in again",
                subtitle: accountHint,
                showSignInAgain: true,
                showUseAnotherAccount: true,
                showPrivacy: true);
        }

        if (current.Status == ChatGptSessionStatus.Ready)
        {
            var accountLine = string.IsNullOrWhiteSpace(current.Email)
                ? "Signed in with ChatGPT"
                : $"Signed in as {current.Email}";

            if (current.Block == ChatGptPlanBlock.LimitReached)
            {
                return Build(
                    badgeText: "Limit reached",
                    chipStyle: "BrandWarningChipStyle",
                    chipTextStyle: "BrandWarningChipTextStyle",
                    title: accountLine,
                    subtitle: "Plan limit reached for connected apps. Try again later, switch to an API key, or use local polish.",
                    showManageUsage: true,
                    showRetry: true,
                    showUseLocalPolish: true,
                    showSignOut: true,
                    showFirstUseBanner: !firstUseNoticeAcknowledged);
            }

            if (current.Block == ChatGptPlanBlock.NotEligible)
            {
                return Build(
                    badgeText: "Plan unavailable",
                    chipStyle: "BrandWarningChipStyle",
                    chipTextStyle: "BrandWarningChipTextStyle",
                    title: accountLine,
                    subtitle: "This ChatGPT account plan does not include connected-app API access. Try another account or use an API key.",
                    showUseAnotherAccount: true,
                    showSignOut: true);
            }

            if (current.Block == ChatGptPlanBlock.PlanUseDisabled)
            {
                return Build(
                    badgeText: "Plan use off",
                    chipStyle: "BrandWarningChipStyle",
                    chipTextStyle: "BrandWarningChipTextStyle",
                    title: accountLine,
                    subtitle: "Connected-app use is turned off in your ChatGPT settings. Turn it on to resume polishing.",
                    showRetry: true,
                    showTurnOnPlanUse: true,
                    showSignOut: true);
            }

            return Build(
                badgeText: "Connected",
                chipStyle: "BrandSuccessChipStyle",
                chipTextStyle: "BrandSuccessChipTextStyle",
                title: accountLine,
                subtitle: "Ready for dictation cleanup with your ChatGPT plan.",
                showManageUsage: true,
                showSignOut: true,
                showFirstUseBanner: !firstUseNoticeAcknowledged);
        }

        return Build(
            badgeText: "Not signed in",
            chipStyle: "BrandNeutralChipStyle",
            chipTextStyle: "BrandNeutralChipTextStyle",
            title: "Sign in with ChatGPT",
            subtitle: hasReturning && !string.IsNullOrWhiteSpace(current.ReturningAccount?.Email)
                ? $"Last used account: {current.ReturningAccount.Email}"
                : "Connect your ChatGPT Plus or Pro account in your browser.",
            showContinue: true,
            showUseAnotherAccount: hasReturning,
            showPrivacy: true,
            showRevocationNotice: showRevocation);
    }

    public static ActivePolishProviderBadgePresentation? DescribeProviderBadge(
        OpenAiAuthMode openAiAuthMode,
        ChatGptSessionSnapshot? snapshot,
        bool storageUnreadable,
        string? unavailableModelId = null)
    {
        if (openAiAuthMode != OpenAiAuthMode.ChatGptPlan)
        {
            return null;
        }

        if (storageUnreadable)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Sign in",
                StatusText: "Saved ChatGPT sign-in could not be read. Sign out and sign in again.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        var current = snapshot ?? ChatGptSessionSnapshot.Empty;
        if (current.Status == ChatGptSessionStatus.SignedOutByServer)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Signed out",
                StatusText: "OpenAI signed you out. Sign in again to keep using your ChatGPT plan.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        if (current.Status != ChatGptSessionStatus.Ready)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Sign in",
                StatusText: "Sign in with ChatGPT to use AI polish.",
                ChipStyleKey: "BrandNeutralChipStyle",
                ChipTextStyleKey: "BrandNeutralChipTextStyle");
        }

        if (current.Block == ChatGptPlanBlock.LimitReached)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Limit reached",
                StatusText: "ChatGPT plan limit reached for connected apps.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        if (current.Block == ChatGptPlanBlock.NotEligible)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Plan unavailable",
                StatusText: "This ChatGPT account plan is not eligible for connected-app polish.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        if (current.Block == ChatGptPlanBlock.PlanUseDisabled)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Plan use off",
                StatusText: "Turn on connected-app plan use in ChatGPT settings.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        if (!string.IsNullOrWhiteSpace(unavailableModelId))
        {
            var modelName = CloudModelDisplayNames.Format(unavailableModelId, PolishProvider.OpenAI);
            return new ActivePolishProviderBadgePresentation(
                BadgeText: "Model unavailable",
                StatusText: $"OpenAI no longer lists {modelName} on your account. Choose another model.",
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        return new ActivePolishProviderBadgePresentation(
            BadgeText: "Ready",
            StatusText: string.IsNullOrWhiteSpace(current.Email)
                ? "Using your ChatGPT plan."
                : $"Using ChatGPT plan ({current.Email}).",
            ChipStyleKey: "BrandSuccessChipStyle",
            ChipTextStyleKey: "BrandSuccessChipTextStyle");
    }

    public static string DescribeFailure(ChatGptSignInFailureKind failureKind) => failureKind switch
    {
        ChatGptSignInFailureKind.UserCancelled or ChatGptSignInFailureKind.Cancelled =>
            "Sign-in was cancelled before finishing. No changes were made.",
        ChatGptSignInFailureKind.TimedOut =>
            "Sign-in timed out before ChatGPT responded. Try again.",
        ChatGptSignInFailureKind.DeniedByUser =>
            "Access was declined in ChatGPT. Try again if you want to connect your account.",
        ChatGptSignInFailureKind.BrowserFailedToOpen =>
            "EnviousWispr could not open your default browser. Check your browser setting and try again.",
        ChatGptSignInFailureKind.ListenerFailed =>
            "EnviousWispr could not listen locally for the browser sign-in redirect.",
        ChatGptSignInFailureKind.ClientIdMismatch =>
            "ChatGPT returned a different app registration than expected. Try again or use another account.",
        ChatGptSignInFailureKind.SavedRegistrationFailed =>
            "Your previous ChatGPT registration could not be reused. Use another account to sign in fresh.",
        ChatGptSignInFailureKind.NetworkError =>
            "Could not reach OpenAI right now. Check your internet connection and try again.",
        ChatGptSignInFailureKind.SessionUnreadable =>
            "EnviousWispr could not store your ChatGPT session on this PC.",
        ChatGptSignInFailureKind.VerificationFailed =>
            "OpenAI sign-in identity verification failed. Try signing in again.",
        _ => "ChatGPT sign-in did not complete. Try again.",
    };

    private static ChatGptPlanPanelPresentation Build(
        string badgeText,
        string chipStyle,
        string chipTextStyle,
        string title,
        string subtitle,
        bool showContinue = false,
        bool showUseAnotherAccount = false,
        bool showOpenBrowser = false,
        bool showCancel = false,
        bool showRetry = false,
        bool showSignInAgain = false,
        bool showManageUsage = false,
        bool showSignOut = false,
        bool showUseLocalPolish = false,
        bool showTurnOnPlanUse = false,
        bool showPrivacy = false,
        bool showFirstUseBanner = false,
        bool showRevocationNotice = false) => new(
        StatusBadgeText: badgeText,
        StatusChipStyleKey: chipStyle,
        StatusChipTextStyleKey: chipTextStyle,
        PrimaryTitle: title,
        SubtitleText: subtitle,
        ShowContinueButton: showContinue,
        ShowUseAnotherAccountButton: showUseAnotherAccount,
        ShowOpenBrowserButton: showOpenBrowser,
        ShowCancelSignInButton: showCancel,
        ShowRetryButton: showRetry,
        ShowSignInAgainButton: showSignInAgain,
        ShowManageUsageButton: showManageUsage,
        ShowSignOutButton: showSignOut,
        ShowUseLocalPolishButton: showUseLocalPolish,
        ShowTurnOnPlanUseButton: showTurnOnPlanUse,
        ShowPrivacyBlock: showPrivacy,
        ShowFirstUseBanner: showFirstUseBanner,
        ShowRevocationUnconfirmedNotice: showRevocationNotice,
        PrivacyLineText: PrivacyLineText,
        PrivacyDetailsText: PrivacyDetailsText,
        FirstUseTitleText: FirstUseBannerTitle,
        FirstUseBodyText: FirstUseBannerBody,
        RevocationNoticeText: RevocationNoticeText);
}
