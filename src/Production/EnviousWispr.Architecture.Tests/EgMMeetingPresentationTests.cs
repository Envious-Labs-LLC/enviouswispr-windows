using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMMeetingPresentationTests
{
    [Fact]
    public void PolishProviderDisplayNameNamesEgMAndLeavesDictationPolishMappingUntouched()
    {
        Assert.Equal("EG-M", PolishProviderCopy.DisplayName(PolishProvider.EgM));
        Assert.Equal("EG-1", PolishProviderCopy.DisplayName(PolishProvider.EgOne));

        // EG-M is for meeting summaries only and never maps to a Dictation AI Polish dropdown index.
        Assert.Equal(0, SettingsPresenter.PolishProviderIndex(PolishProvider.EgM));
    }

    [Fact]
    public void MeetingSummaryEngineCatalogIncludesEgMAfterOffAndPreservesOptInDefault()
    {
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);

        var choices = MeetingSummaryEngineCatalog.Choices;
        Assert.Equal(PolishProvider.None, choices[0].Provider);
        Assert.Equal(PolishProvider.EgM, choices[1].Provider);
        Assert.Contains("EG-M", choices[1].Label, StringComparison.Ordinal);
        Assert.DoesNotContain(choices, c => c.Provider is PolishProvider.EgOne or PolishProvider.S1Mini);

        for (var i = 0; i < choices.Count; i++)
        {
            Assert.Equal(i, MeetingSummaryEngineCatalog.IndexFor(choices[i].Provider));
            Assert.Equal(choices[i].Provider, MeetingSummaryEngineCatalog.ProviderForIndex(i));
        }

        Assert.Equal(0, MeetingSummaryEngineCatalog.IndexFor(PolishProvider.EgOne));
        Assert.Equal(PolishProvider.None, MeetingSummaryEngineCatalog.ProviderForIndex(-1));
        Assert.Equal(PolishProvider.None, MeetingSummaryEngineCatalog.ProviderForIndex(99));
    }

    [Fact]
    public void MeetingSummaryCardPresentationHandlesAllEgMStatesOnSettingsAndDetailCards()
    {
        var unobservedSettings = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.EgM,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false),
            isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, unobservedSettings.State);
        Assert.Equal("EG-M", unobservedSettings.EngineTitle);
        Assert.Equal("Needs setup", unobservedSettings.StatusBadgeText);
        Assert.False(unobservedSettings.ShowCredentialLink);

        var lowMemoryState = new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: true,
            HasServerExecutable: true,
            IsRamSupported: false,
            InstalledRamGb: 8d,
            DeliveryStage: SpeechModelDelivery.Missing);
        var lowRamContext = new MeetingSummaryReadinessContext(
            SummaryProvider: PolishProvider.EgM,
            SummaryModelId: EgMModelCatalog.ModelId,
            IsOllamaEndpointValid: false,
            HasCloudCredential: false,
            EgMState: lowMemoryState);

        var lowRamSettings = MeetingSummaryCardPresentation.DescribeSettings(lowRamContext, isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, lowRamSettings.State);
        Assert.Equal("Unavailable", lowRamSettings.StatusBadgeText);
        Assert.Equal("BrandWarningChipStyle", lowRamSettings.ChipStyleKey);
        Assert.Contains("Requires 16 GB memory", lowRamSettings.DetailText, StringComparison.Ordinal);
        Assert.False(lowRamSettings.ShowCredentialLink);

        var lowRamDetail = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "[00:00] You: Discussed quarterly targets.",
            notesText: null,
            hasExistingSummary: false,
            lowRamContext);
        Assert.False(lowRamDetail.IsReady);
        Assert.False(lowRamDetail.CanWriteSummary);
        Assert.True(lowRamDetail.ShowReadinessExplanation);
        Assert.Contains("Requires 16 GB memory", lowRamDetail.ExplanationText, StringComparison.Ordinal);
        Assert.True(lowRamDetail.ShowSettingsAction);
        Assert.Equal(MeetingSummarySettingsTarget.MeetingsSummarySettings, lowRamDetail.SettingsTarget);

        var missingState = new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: true,
            HasServerExecutable: true,
            IsRamSupported: true,
            InstalledRamGb: 32d,
            DeliveryStage: SpeechModelDelivery.Missing);
        var missingSettings = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                PolishProvider.EgM,
                null,
                false,
                false,
                EgMState: missingState),
            isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, missingSettings.State);
        Assert.Equal("Needs setup", missingSettings.StatusBadgeText);
        Assert.Equal("Download EG-M (~6.5 GB) to summarize meetings locally on this PC.", missingSettings.DetailText);

        var downloadingState = missingState with
        {
            DeliveryStage = SpeechModelDelivery.Downloading,
            DownloadPercent = 42.4,
            StatusDetail = "Downloading EG-M (42%)...",
        };
        var downloadingSettings = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                PolishProvider.EgM,
                null,
                false,
                false,
                EgMState: downloadingState),
            isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, downloadingSettings.State);
        Assert.Equal("Downloading...", downloadingSettings.StatusBadgeText);
        Assert.Equal("BrandAccentChipStyle", downloadingSettings.ChipStyleKey);
        Assert.Equal("Downloading EG-M (42%)...", downloadingSettings.DetailText);

        var missingRuntimeState = new EgMModelState(
            IsInstalled: true,
            CanRemove: true,
            HasBundledManifest: true,
            HasServerExecutable: false,
            IsRamSupported: true,
            InstalledRamGb: 32d,
            DeliveryStage: SpeechModelDelivery.Installed);
        var missingRuntimeSettings = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                PolishProvider.EgM,
                null,
                false,
                false,
                EgMState: missingRuntimeState),
            isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, missingRuntimeSettings.State);
        Assert.Equal("Needs setup", missingRuntimeSettings.StatusBadgeText);
        Assert.Contains("runtime was not found", missingRuntimeSettings.DetailText, StringComparison.Ordinal);

        var readyState = missingRuntimeState with { HasServerExecutable = true, InstalledVersion = "1.0.0" };
        var readyContext = new MeetingSummaryReadinessContext(
            PolishProvider.EgM,
            EgMModelCatalog.ModelId,
            false,
            false,
            EgMState: readyState);
        var readySettings = MeetingSummaryCardPresentation.DescribeSettings(readyContext, isExpanded: false);
        Assert.Equal(MeetingSummaryCardState.Ready, readySettings.State);
        Assert.Equal("Ready", readySettings.StatusBadgeText);
        Assert.Equal("BrandSuccessChipStyle", readySettings.ChipStyleKey);
        Assert.Equal("Summarizes meetings on this PC with EG-M.", readySettings.DetailText);
        Assert.False(readySettings.ShowCredentialLink);

        var readyDetail = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "[00:00] You: Discussed quarterly targets.",
            notesText: null,
            hasExistingSummary: true,
            readyContext);
        Assert.True(readyDetail.IsReady);
        Assert.True(readyDetail.CanWriteSummary);
        Assert.Equal("Write again", readyDetail.ButtonText);
        Assert.False(readyDetail.ShowReadinessExplanation);
        Assert.False(readyDetail.ShowSettingsAction);
    }

    [Fact]
    public void MeetingEgMCardPresentationCoversAllInstallAndErrorStates()
    {
        var unknown = EgMModelState.Unknown(installedRamGb: 15.99);
        Assert.False(unknown.IsRamSupported);
        Assert.Equal(SpeechModelDelivery.Unknown, unknown.DeliveryStage);

        var missing = new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: true,
            HasServerExecutable: true,
            IsRamSupported: true,
            InstalledRamGb: 32d,
            DeliveryStage: SpeechModelDelivery.Missing);
        var missingCard = MeetingEgMCardPresentation.Describe(missing);
        Assert.False(missingCard.IsReady);
        Assert.False(missingCard.IsBlockedByMemory);
        Assert.Equal("Not installed", missingCard.StatusText);
        Assert.Equal("Download EG-M (~6.5 GB) to summarize meetings locally on this PC.", missingCard.StatusDetail);
        Assert.True(missingCard.ShowDownloadButton);
        Assert.True(missingCard.DownloadButtonEnabled);
        Assert.Equal("Download (~6.5 GB)", missingCard.DownloadButtonText);
        Assert.False(missingCard.ShowProgress);
        Assert.False(missingCard.ShowCancelButton);
        Assert.False(missingCard.ShowRemoveButton);

        var blockedDuringOther = MeetingEgMCardPresentation.Describe(missing, otherDownloadInFlight: true);
        Assert.True(blockedDuringOther.ShowDownloadButton);
        Assert.False(blockedDuringOther.DownloadButtonEnabled);

        var downloadingCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                DeliveryStage = SpeechModelDelivery.Downloading,
                DownloadPercent = 63.6,
            });
        Assert.Equal("Downloading (64%)", downloadingCard.StatusText);
        Assert.Equal("64%", downloadingCard.ProgressText);
        Assert.True(downloadingCard.ShowProgress);
        Assert.Equal(63.6, downloadingCard.DownloadPercent);
        Assert.True(downloadingCard.ShowCancelButton);
        Assert.False(downloadingCard.ShowDownloadButton);
        Assert.False(downloadingCard.ShowRemoveButton);

        var activatingCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                IsInstalled = true,
                DeliveryStage = SpeechModelDelivery.Activating,
            });
        Assert.False(activatingCard.IsReady);
        Assert.Equal("Activating...", activatingCard.StatusText);
        Assert.False(activatingCard.ShowDownloadButton);
        Assert.False(activatingCard.ShowCancelButton);
        Assert.False(activatingCard.ShowRemoveButton);

        var cancelledCard = MeetingEgMCardPresentation.Describe(
            missing with { DeliveryStage = SpeechModelDelivery.Cancelled });
        Assert.Equal("Download cancelled", cancelledCard.StatusText);
        Assert.True(cancelledCard.ShowDownloadButton);
        Assert.True(cancelledCard.DownloadButtonEnabled);
        Assert.Equal("Retry download", cancelledCard.DownloadButtonText);

        var failedCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                DeliveryStage = SpeechModelDelivery.Failed,
                StatusDetail = "Not enough free disk space.",
            });
        Assert.Equal("Download failed", failedCard.StatusText);
        Assert.Equal("Not enough free disk space.", failedCard.StatusDetail);
        Assert.Equal("BrandErrorChipStyle", failedCard.ChipStyleKey);
        Assert.True(failedCard.ShowDownloadButton);
        Assert.Equal("Retry download", failedCard.DownloadButtonText);

        var lowMemoryCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                IsRamSupported = false,
                InstalledRamGb = 8d,
            });
        Assert.True(lowMemoryCard.IsBlockedByMemory);
        Assert.False(lowMemoryCard.IsReady);
        Assert.Equal("Requires 16 GB memory", lowMemoryCard.StatusText);
        Assert.Contains("8 GB", lowMemoryCard.StatusDetail, StringComparison.Ordinal);
        Assert.True(lowMemoryCard.ShowDownloadButton);
        Assert.False(lowMemoryCard.DownloadButtonEnabled);

        var missingRuntimeCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                IsInstalled = true,
                CanRemove = true,
                HasServerExecutable = false,
                DeliveryStage = SpeechModelDelivery.Installed,
            });
        Assert.False(missingRuntimeCard.IsReady);
        Assert.Equal("Needs setup", missingRuntimeCard.StatusText);
        Assert.Contains("runtime was not found", missingRuntimeCard.StatusDetail, StringComparison.Ordinal);
        Assert.False(missingRuntimeCard.ShowDownloadButton);
        Assert.True(missingRuntimeCard.ShowRemoveButton);
        Assert.True(missingRuntimeCard.RemoveButtonEnabled);

        var readyCard = MeetingEgMCardPresentation.Describe(
            missing with
            {
                IsInstalled = true,
                CanRemove = true,
                HasServerExecutable = true,
                DeliveryStage = SpeechModelDelivery.Installed,
                BundleSizeText = "6.5 GB",
                InstalledVersion = "1.0.0",
            });
        Assert.True(readyCard.IsReady);
        Assert.Equal("Installed · Ready", readyCard.StatusText);
        Assert.Equal("Summarizes meetings on this PC with EG-M.", readyCard.StatusDetail);
        Assert.Contains("v1.0.0", readyCard.SpecsText, StringComparison.Ordinal);
        Assert.Equal("BrandSuccessChipStyle", readyCard.ChipStyleKey);
        Assert.False(readyCard.ShowDownloadButton);
        Assert.False(readyCard.ShowCancelButton);
        Assert.True(readyCard.ShowRemoveButton);
        Assert.True(readyCard.RemoveButtonEnabled);

        var removingCard = MeetingEgMCardPresentation.Describe(missing with { IsInstalled = true, CanRemove = true }, isRemoving: true);
        Assert.Equal("Removing...", removingCard.StatusText);
        Assert.False(removingCard.ShowRemoveButton);
        Assert.False(removingCard.ShowDownloadButton);

        var removalDialog = MeetingEgMCardPresentation.DescribeRemovalDialog("6.5 GB");
        Assert.Equal("Remove EG-M?", removalDialog.Title);
        Assert.Contains("6.5 GB", removalDialog.Message, StringComparison.Ordinal);
        Assert.Equal("Remove model", removalDialog.ConfirmButtonText);
        Assert.Equal("Keep model", removalDialog.CancelButtonText);
    }

    [Fact]
    public void MeetingSummaryCopyFormatsEgMFailureReasonsWithoutNetworkBlame()
    {
        var notInstalled = MeetingSummaryCopy.FailureMessage(
            MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.EgMNotInstalled),
            PolishProvider.EgM);
        Assert.Contains("EG-M", notInstalled, StringComparison.Ordinal);
        Assert.Contains("EnviousMeet settings", notInstalled, StringComparison.Ordinal);

        var memoryTooLow = MeetingSummaryCopy.FailureMessage(
            MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.EgMMemoryTooLow),
            PolishProvider.EgM);
        Assert.Contains("16 GB memory", memoryTooLow, StringComparison.Ordinal);

        var timedOutEgM = MeetingSummaryCopy.FailureMessage(
            MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.TimedOut),
            PolishProvider.EgM);
        Assert.Contains("EG-M", timedOutEgM, StringComparison.Ordinal);
        Assert.DoesNotContain("connection", timedOutEgM, StringComparison.OrdinalIgnoreCase);

        var unavailableEgM = MeetingSummaryCopy.FailureMessage(
            MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.ProviderUnavailable),
            PolishProvider.EgM);
        Assert.Contains("EG-M", unavailableEgM, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "eg-m")]
    [InlineData("en", "egm")]
    [InlineData("de", "eg-m")]
    [InlineData("es", "eg-m")]
    [InlineData("fr", "eg-m")]
    public void SettingsSearchFindsMeetingSummaryEngineForEgMQueries(string language, string query)
    {
        var words = LocCatalog.Load(language);
        var matches = SettingsSearchCatalog.SearchIn(words, query);

        Assert.NotEmpty(matches);
        Assert.Equal("meetings.summary-provider", matches[0].Entry.Id);

        var egOneMatches = SettingsSearchCatalog.SearchIn(words, "eg-1");
        Assert.NotEmpty(egOneMatches);
        Assert.Equal("ai-polish.eg1", egOneMatches[0].Entry.Id);
    }

    [Theory]
    [InlineData("de", "Erfordert 16 GB Arbeitsspeicher")]
    [InlineData("es", "Requiere 16 GB de memoria")]
    [InlineData("fr", "Nécessite 16 Go de mémoire")]
    public void LocalizationsTranslateEgMRequires16GbMemory(string language, string expected)
    {
        var words = LocCatalog.Load(language);
        Assert.Equal(expected, words.T("Requires 16 GB memory"));
    }
}
