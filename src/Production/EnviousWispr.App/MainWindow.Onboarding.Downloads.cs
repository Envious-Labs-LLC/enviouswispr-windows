using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>First setup's download screen: the cards, and the title and note that follow them.</summary>
public sealed partial class MainWindow
{
    private void DrawOnboardingDownloads()
    {
        var snapshot = _onboardingDownloadSnapshot;
        // A visit from the Models button may follow a change of mind, so the cards name what is downloading.
        var asked = SpeechModels.All.FirstOrDefault(model => model.ModelId == snapshot?.Speech.ModelId);
        var speechName = Loc.Format("{0} speech model", (asked ?? SpeechModels.For(_onboarding.Choices.SpeechEngine)).Name);
        OnboardingSpeechDownloadNameText.Text = speechName;

        var speechStage = snapshot?.Speech.Stage ?? (_onboarding.Model == SpeechModelDelivery.Installed
            ? OnboardingDownloadStage.Installed
            : OnboardingDownloadStage.Pending);
        var speechPercent = snapshot?.Speech.Percent ?? (speechStage == OnboardingDownloadStage.Installed ? 100 : 0);
        OnboardingSpeechDownloadProgress.Value = Math.Clamp(speechPercent, 0, 100);
        OnboardingSpeechDownloadProgress.IsIndeterminate = speechStage == OnboardingDownloadStage.Activating;
        OnboardingSpeechDownloadBadgeText.Text = FormatDownloadStageBadge(speechStage, speechPercent);
        SetLiveText(
            OnboardingSpeechDownloadDetailText,
            FormatDownloadDetailText(snapshot?.Speech, speechStage, isPolish: false));

        var showPolishCard = _onboarding.RequiresLocalEgOne;
        OnboardingPolishDownloadCard.Visibility = showPolishCard ? Visibility.Visible : Visibility.Collapsed;
        if (showPolishCard)
        {
            var polishName = EnginePolishPresentation.DescribeEgOneTier(
                EgOneModelCatalog.NormalizeOrDefault(snapshot?.Polish?.ModelId ?? _onboarding.Choices.EgOneModelId)).Title;
            OnboardingPolishDownloadNameText.Text = Loc.Format("{0} AI polish", polishName);

            var polishSnapshot = snapshot?.Polish;
            var polishStage = polishSnapshot?.Stage ?? (_onboarding.PolishModel == SpeechModelDelivery.Installed
                ? OnboardingDownloadStage.Installed
                : OnboardingDownloadStage.Pending);
            var polishPercent = polishSnapshot?.Percent ?? (polishStage == OnboardingDownloadStage.Installed ? 100 : 0);
            OnboardingPolishDownloadProgress.Value = Math.Clamp(polishPercent, 0, 100);
            OnboardingPolishDownloadProgress.IsIndeterminate = polishStage == OnboardingDownloadStage.Activating;
            OnboardingPolishDownloadBadgeText.Text = FormatDownloadStageBadge(polishStage, polishPercent);
            SetLiveText(
                OnboardingPolishDownloadDetailText,
                FormatDownloadDetailText(polishSnapshot, polishStage, isPolish: true));
        }

        // Not while the line is lost: nothing is slow, nothing is arriving.
        OnboardingSlowNetworkBanner.Visibility = _onboardingSlowDownloadBannerVisible &&
            snapshot?.IsRunning == true &&
            snapshot.Speech.WaitingForLine != true &&
            snapshot.Polish?.WaitingForLine != true
                ? Visibility.Visible
                : Visibility.Collapsed;

        var canCancel = snapshot?.Speech.CanCancel == true || snapshot?.Polish?.CanCancel == true;
        var canRetry = snapshot?.Speech.CanRetry == true || snapshot?.Polish?.CanRetry == true;
        var polishFailed = snapshot?.Polish is { Stage: OnboardingDownloadStage.Failed or OnboardingDownloadStage.Cancelled or OnboardingDownloadStage.CannotDownload };
        OnboardingDownloadCancelButton.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        OnboardingDownloadRetryButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        OnboardingDownloadRetryButton.Content = OnboardingCopy.DownloadsRetryLabel(
            OnboardingCopy.OnlyPaused(DownloadCards(), snapshot?.Speech.StartFailed == true));
        OnboardingDownloadSkipPolishButton.Visibility = showPolishCard && polishFailed
            ? Visibility.Visible
            : Visibility.Collapsed;

        var cards = DownloadCards();
        var note = OnboardingCopy.DownloadsFooter(cards[0], cards, snapshot?.Speech.StartFailed == true);
        OnboardingDownloadsNoteText.Text = note ?? string.Empty;
        OnboardingDownloadsNoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FormatDownloadDetailText(
        OnboardingModelDownloadState? state,
        OnboardingDownloadStage stage,
        bool isPolish)
    {
        if (state is { WaitingForLine: true })
        {
            return ModelDownloadWords.ConnectionLost;
        }

        if (state is not null && state.Stage == OnboardingDownloadStage.Downloading && state.TotalBytes > 0)
        {
            if (ModelDownloadWords.IsChecking(state.CompletedBytes, state.TotalBytes))
            {
                return ModelDownloadWords.Checking;
            }

            var doneLabel = SizeText.Shown(WindowsSetupRules.FormatDownloadLabel(state.CompletedBytes), Loc.Language);
            var totalLabel = SizeText.Shown(WindowsSetupRules.FormatDownloadLabel(state.TotalBytes), Loc.Language);
            return Loc.Format("{0} of {1} downloaded", doneLabel, totalLabel);
        }

        if (!string.IsNullOrWhiteSpace(state?.StatusDetail))
        {
            return state.StatusDetail!;
        }

        return stage == OnboardingDownloadStage.Installed
            ? Loc.T("Verified and ready on this PC.")
            : isPolish
                ? Loc.T("Waiting to download local AI polish...")
                : Loc.T("Preparing speech model download...");
    }

    private static string FormatDownloadStageBadge(OnboardingDownloadStage stage, double percent) => stage switch
    {
        OnboardingDownloadStage.Installed => Loc.T("Ready"),
        OnboardingDownloadStage.Downloading => Loc.Format("{0}%", Math.Round(percent)),
        OnboardingDownloadStage.Activating => Loc.T("Starting"),
        OnboardingDownloadStage.Cancelled => Loc.T("Paused"),
        OnboardingDownloadStage.Failed => Loc.T("Failed"),
        OnboardingDownloadStage.CannotDownload => Loc.T("Unavailable"),
        _ => Loc.T("Queued"),
    };

    private (string Title, string Subtitle) DescribeDownloadsHeader() =>
        OnboardingCopy.DownloadsHeader(
            DownloadCards(),
            _onboardingDownloadSnapshot?.Speech.StartFailed == true,
            _onboardingDownloadSnapshot?.Speech.DriveFull == true ||
                _onboardingDownloadSnapshot?.Polish?.DriveFull == true);

    // What the last check knows about each download: the speech model, then AI polish when setup asked for it.
    private List<SpeechModelDelivery> GateCards() =>
        _onboarding.RequiresLocalEgOne
            ? [_onboarding.Model, _onboarding.PolishModel]
            : [_onboarding.Model];

    // What each card on the downloads screen shows. A download waiting its turn is under way too.
    private List<SpeechModelDelivery> DownloadCards()
    {
        var snapshot = _onboardingDownloadSnapshot;
        var cards = new List<SpeechModelDelivery>
        {
            DownloadCard(snapshot?.Speech.Stage, _onboarding.Model),
        };
        if (_onboarding.RequiresLocalEgOne)
        {
            cards.Add(DownloadCard(snapshot?.Polish?.Stage, _onboarding.PolishModel));
        }

        return cards;
    }

    private static SpeechModelDelivery DownloadCard(OnboardingDownloadStage? stage, SpeechModelDelivery onPc) =>
        stage switch
        {
            null => onPc == SpeechModelDelivery.Installed ? onPc : SpeechModelDelivery.Downloading,
            OnboardingDownloadStage.Pending => SpeechModelDelivery.Downloading,
            { } started => ToSpeechModelDelivery(started),
        };

    // Every byte is here and the engine would not take it: said by the download, or by the engine itself.
    private bool SpeechWouldNotStart() =>
        _onboardingDownloadSnapshot?.Speech.StartFailed == true ||
        (!_onboarding.IsSpeechReady &&
            _onboarding.Model == SpeechModelDelivery.Installed &&
            _onboarding.Engine == SpeechEngineReadiness.Unavailable);
}
