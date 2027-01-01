using EnviousWispr.Core.Input;
using System.ComponentModel;
using System.Globalization;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>13-screen Fluent 2 onboarding walkthrough rendering and theme-aware styling.</summary>
public sealed partial class MainWindow
{
    private void RenderOnboarding()
    {
        if (!IsOnboardingLoaded || OnboardingView is not { Visibility: Visibility.Visible })
        {
            StopOnboardingTimers();
            OnboardingKeyRehearsalActiveChanged?.Invoke(false);
            OnboardingPracticeLanguageOverrideChanged?.Invoke(null);
            return;
        }

        EnsureOnboardingChromeBuilt();
        var step = _onboarding.Step;
        var previousStep = _drawnStep;
        var screenChanged = previousStep != step;

        if (screenChanged && previousStep == OnboardingStep.Key)
        {
            CancelOnboardingKeyCapture();
            _onboardingRehearsalKeyDown = false;
            _onboardingKeyHoldTimer.Stop();
        }

        if (screenChanged && step != OnboardingStep.GettingReady)
        {
            _onboardingSlowPolishTimer.Stop();
            _onboardingSlowPolishCardVisible = false;
        }

        ReportOnboardingKeyRehearsal();
        OnboardingPracticeLanguageOverrideChanged?.Invoke(
            step == OnboardingStep.Practice
                ? LanguageCatalog.NormalizeOrDefault(_onboarding.Choices.LanguageCode)
                : null);

        if (screenChanged && step == OnboardingStep.Practice && _dictationActive && !_onboarding.TakeInFlight)
        {
            _onboarding.TakeStarted(OnboardingPracticeBox.Text);
        }

        ArmMicrophonePoll();
        ArmSlowPolishGateTimer(step);
        ArmSlowDownloadBannerTimer(step);
        DrawOnboardingChrome(step);
        DrawOnboardingRainbowLips(step, screenChanged);
        DrawOnboardingStepHeader(step);
        SetVisibleOnboardingPanels(step);

        var focusedBefore = FocusedOnboardingControl();
        switch (step)
        {
            case OnboardingStep.Welcome:
                break;
            case OnboardingStep.Language:
                DrawOnboardingLanguage();
                break;
            case OnboardingStep.SpeechPick:
                DrawOnboardingSpeechPick();
                break;
            case OnboardingStep.SpeechCompare:
                DrawOnboardingSpeechCompare();
                break;
            case OnboardingStep.PolishIntro:
                DrawOnboardingPolishIntro();
                break;
            case OnboardingStep.PolishPick:
                DrawOnboardingPolishPick();
                break;
            case OnboardingStep.PolishSeeAll:
                DrawOnboardingPolishSeeAll();
                break;
            case OnboardingStep.Downloads:
                DrawOnboardingDownloads();
                break;
            case OnboardingStep.Permissions:
                DrawOnboardingPermissions();
                break;
            case OnboardingStep.Key:
                DrawOnboardingKey();
                break;
            case OnboardingStep.GettingReady:
                DrawOnboardingGettingReady();
                break;
            case OnboardingStep.Practice:
                DrawOnboardingPractice();
                break;
            case OnboardingStep.Closing:
                DrawOnboardingClosing(restartFilm: screenChanged);
                break;
        }

        DrawOnboardingFooter(step);

        if (!screenChanged)
        {
            RescueOnboardingFocus(focusedBefore);
        }

        if (screenChanged)
        {
            _drawnStep = step;
            _drawnPractice = _onboarding.PracticeState;
            _drawnGate = _onboarding.EvaluateGate();
            OnboardingScroll.ChangeView(null, 0, null, disableAnimation: true);
            PlayOnboardingStageEntrance(previousStep, step);
            FocusOnboardingScreen(step);
            // Say which step a screen reader has landed on. The first and last screens speak for themselves.
            if (previousStep is not null && OnboardingStepHeader.Visibility == Visibility.Visible)
            {
                Announce($"{OnboardingTitle.Text}. {OnboardingSubtitle.Text}");
            }
        }
        else if (step == OnboardingStep.Practice && _drawnPractice != _onboarding.PracticeState)
        {
            _drawnPractice = _onboarding.PracticeState;
            Announce($"{OnboardingTitle.Text}. {OnboardingSubtitle.Text}");
        }
        else if (step == OnboardingStep.GettingReady && _drawnGate != _onboarding.EvaluateGate())
        {
            _drawnGate = _onboarding.EvaluateGate();
        }
    }

    private void DrawOnboardingChrome(OnboardingStep step)
    {
        var showBack = _onboarding.CanGoBack && step != OnboardingStep.Closing;
        var showProgress = OnboardingFlow.ShowsProgressStrip(step);
        var pillSummary = _onboardingDownloadSnapshot is null
            ? null
            : OnboardingDownloadCoordinator.FormatBackgroundPillSummary(_onboardingDownloadSnapshot);
        var showDownloadPill = !string.IsNullOrWhiteSpace(pillSummary) &&
            step is not (OnboardingStep.Welcome or OnboardingStep.Downloads or OnboardingStep.Closing);

        OnboardingBackButton.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
        OnboardingProgressGrid.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        OnboardingDownloadPillButton.Visibility = showDownloadPill ? Visibility.Visible : Visibility.Collapsed;
        OnboardingChromeBar.Visibility = showBack || showProgress || showDownloadPill
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (showProgress)
        {
            var currentNum = OnboardingFlow.PrimaryStepNumberFor(step);
            var activeBrush = ResolveWindowThemeBrush("BrandAccentSolidBrush");
            var idleBrush = ResolveWindowThemeBrush("BrandDividerBrush");
            for (var i = 0; i < _onboardingProgressSegments.Length; i++)
            {
                _onboardingProgressSegments[i].Background = i < currentNum ? activeBrush : idleBrush;
            }
        }

        if (showDownloadPill && pillSummary is not null)
        {
            OnboardingDownloadPillText.Text =
                OnboardingDownloadCoordinator.FormatBackgroundPillShortSummary(_onboardingDownloadSnapshot!) ?? pillSummary;
            ToolTipService.SetToolTip(OnboardingDownloadPillButton, pillSummary);
            var isDone = _onboardingDownloadSnapshot is { IsSpeechReady: true, IsPolishReady: true } snap &&
                string.IsNullOrWhiteSpace(snap.FailureMessage);
            OnboardingDownloadPillDot.Fill = ResolveWindowThemeBrush(
                isDone ? "BrandSuccessBrush" : "BrandAccentBrush");
        }
    }

    private void DrawOnboardingStepHeader(OnboardingStep step)
    {
        if (step is OnboardingStep.Welcome or OnboardingStep.Closing or OnboardingStep.Done)
        {
            OnboardingStepHeader.Visibility = Visibility.Collapsed;
            return;
        }

        OnboardingStepHeader.Visibility = Visibility.Visible;
        OnboardingStepText.Text = OnboardingCopy.MilestoneLabel(step).ToUpperInvariant();
        var micVerified = _onboarding.MicrophoneConsent == MicrophoneConsent.Allowed;
        var polishDeferred = _onboardingPolishDeferredInPractice &&
            _onboarding.PolishModel != SpeechModelDelivery.Installed;

        var (title, subtitle) = step switch
        {
            OnboardingStep.Language => (
                Loc.T("Which language do you dictate in?"),
                Loc.T("Pick automatic detection or lock a language for higher recognition accuracy.")),
            OnboardingStep.SpeechPick => (
                Loc.T("Meet your speech model"),
                Loc.T("Tuned to your language and PC hardware, running privately offline.")),
            OnboardingStep.SpeechCompare => (
                Loc.T("Compare speech models"),
                Loc.T("Every model runs privately on your PC with zero audio leaving this device.")),
            OnboardingStep.PolishIntro => (
                Loc.T("Cleaner writing that still sounds like you"),
                Loc.T("Optional AI polish strips filler words, fixes grammar, and formats cleanly.")),
            OnboardingStep.PolishPick => (
                Loc.T("Meet EG-1"),
                OnboardingCopy.PolishPickSubtitle(_onboarding.Choices.PolishChoice)),
            OnboardingStep.PolishSeeAll => (
                Loc.T("Choose your AI polish option"),
                Loc.T("Pick any local EG-1 size or connect your own OpenAI, Gemini, or Claude key.")),
            OnboardingStep.Downloads => DescribeDownloadsHeader(),
            OnboardingStep.Permissions => (
                OnboardingCopy.PermissionsHeadline(micVerified),
                OnboardingCopy.PermissionsSubtitle),
            OnboardingStep.Key => (
                Loc.T("Meet your dictation key"),
                Loc.T("Pick the shortcut you will use anywhere on Windows and try it below.")),
            OnboardingStep.GettingReady => OnboardingCopy.GateHeader(
                GateCards(),
                SpeechWouldNotStart(),
                _onboarding.EvaluateGate()),
            OnboardingStep.Practice => (
                OnboardingCopy.PracticeHeadline(_onboarding.PracticeState, _onboarding.PracticeSucceeded, polishDeferred),
                OnboardingCopy.PracticeSubhead(
                    _onboarding.PracticeState,
                    _onboarding.PracticeSucceeded,
                    HotkeyGestureText.Readable(_onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? "Ctrl+Win"),
                    _onboarding.Choices.RecordingMode,
                    _onboarding.MissedTo,
                    polishDeferred,
                    SetupLanguageMetadata.GetPracticeLine(
                        _onboarding.Choices.LanguageCode,
                        PracticeFallbackCulture()),
                    _onboarding.PracticeFailure)),
            _ => (Loc.T("Setup"), string.Empty),
        };
        // The title over the downloads changes under the person's eyes; say so once to a screen reader.
        var turned = _drawnStep == step &&
            step is OnboardingStep.Downloads or OnboardingStep.GettingReady &&
            !string.Equals(OnboardingTitle.Text, title, StringComparison.Ordinal);
        OnboardingTitle.Text = title;
        OnboardingSubtitle.Text = subtitle;
        if (turned)
        {
            Announce($"{title}. {subtitle}");
        }
    }

    private void SetVisibleOnboardingPanels(OnboardingStep step)
    {
        OnboardingWelcomePanel.Visibility = step == OnboardingStep.Welcome ? Visibility.Visible : Visibility.Collapsed;
        OnboardingLanguagePanel.Visibility = step == OnboardingStep.Language ? Visibility.Visible : Visibility.Collapsed;
        OnboardingSpeechPickPanel.Visibility = step == OnboardingStep.SpeechPick ? Visibility.Visible : Visibility.Collapsed;
        OnboardingSpeechComparePanel.Visibility = step == OnboardingStep.SpeechCompare ? Visibility.Visible : Visibility.Collapsed;
        OnboardingPolishIntroPanel.Visibility = step == OnboardingStep.PolishIntro ? Visibility.Visible : Visibility.Collapsed;
        if (OnboardingPolishDemo is not null)
        {
            OnboardingPolishDemo.Visibility = step == OnboardingStep.PolishIntro ? Visibility.Visible : Visibility.Collapsed;
        }
        OnboardingPolishPickPanel.Visibility = step == OnboardingStep.PolishPick ? Visibility.Visible : Visibility.Collapsed;
        OnboardingPolishSeeAllPanel.Visibility = step == OnboardingStep.PolishSeeAll ? Visibility.Visible : Visibility.Collapsed;
        OnboardingDownloadsPanel.Visibility = step == OnboardingStep.Downloads ? Visibility.Visible : Visibility.Collapsed;
        OnboardingPermissionsPanel.Visibility = step == OnboardingStep.Permissions ? Visibility.Visible : Visibility.Collapsed;
        OnboardingKeyPanel.Visibility = step == OnboardingStep.Key ? Visibility.Visible : Visibility.Collapsed;
        OnboardingGettingReadyPanel.Visibility = step == OnboardingStep.GettingReady ? Visibility.Visible : Visibility.Collapsed;
        OnboardingPracticePanel.Visibility = step == OnboardingStep.Practice ? Visibility.Visible : Visibility.Collapsed;
        OnboardingClosingPanel.Visibility = step == OnboardingStep.Closing ? Visibility.Visible : Visibility.Collapsed;
        if (OnboardingClosingFilm is not null)
        {
            OnboardingClosingFilm.Visibility = step == OnboardingStep.Closing ? Visibility.Visible : Visibility.Collapsed;
            if (step != OnboardingStep.Closing)
            {
                OnboardingClosingFilm.Pause();
            }
        }
    }

    private void DrawOnboardingLanguage()
    {
        var code = _onboarding.Choices.LanguageCode;
        var isAuto = string.IsNullOrWhiteSpace(code) ||
            string.Equals(code, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase);

        _onboardingIsUpdatingLanguageUi = true;
        try
        {
            OnboardingDetectAutoCard.IsChecked = isAuto;
        }
        finally
        {
            _onboardingIsUpdatingLanguageUi = false;
        }

        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(code);
        _onboardingRecommendation = rec;
        var badgeEngine = rec.Speech.PrimaryEngine;
        var parakeetRecommended = badgeEngine == FinalAsrEngine.Parakeet;
        OnboardingLanguageEngineBadgeText.Text = badgeEngine switch
        {
            FinalAsrEngine.Parakeet => Loc.T("Parakeet \u00B7 25 languages"),
            FinalAsrEngine.Whisper => Loc.T("Whisper \u00B7 99+ languages"),
            FinalAsrEngine.CohereLarge => Loc.T("Cohere Large \u00B7 14 languages"),
            FinalAsrEngine.CohereSmall => Loc.T("Cohere Small \u00B7 14 languages"),
        };
        ApplyOnboardingStyle(OnboardingLanguageEngineBadge, parakeetRecommended ? "BrandAccentChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(OnboardingLanguageEngineBadgeText, parakeetRecommended ? "BrandAccentChipTextStyle" : "BrandNeutralChipTextStyle");
        OnboardingLanguageEngineDot.Fill = ResolveWindowThemeBrush(
            parakeetRecommended ? "BrandAccentBrush" : "BrandTextSecondaryBrush");

        if (!isAuto && rec.Speech.PrimaryEngine != FinalAsrEngine.Parakeet && !string.IsNullOrWhiteSpace(rec.Speech.ParakeetUnavailableReason))
        {
            OnboardingLanguageAdviceCard.Visibility = Visibility.Visible;
            // "Doesn't support Japanese" has no subject on this screen; "Parakeet is less accurate for Greek" has one.
            var reason = rec.Speech.IsParakeetAvailable
                ? rec.Speech.ParakeetUnavailableReason
                : Loc.Format("{0} doesn't support {1}", SpeechModels.Parakeet.Name, rec.EffectiveLanguageEntry is { } unsupported ? LanguageScreenNames.InSentence(unsupported.Code, unsupported.EnglishName) : Loc.T("your language"));
            OnboardingLanguageAdviceText.Text = Loc.Format(
                "{0}. EnviousWispr will recommend {1} on the next step.",
                reason,
                SpeechModels.For(rec.Speech.PrimaryEngine).Name);
        }
        else
        {
            OnboardingLanguageAdviceCard.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_suggestedSystemLanguageCode) &&
            LanguageCatalog.TryGetEntry(_suggestedSystemLanguageCode, out var suggestedEntry) &&
            !string.Equals(code, suggestedEntry.Code, StringComparison.OrdinalIgnoreCase))
        {
            OnboardingSuggestedLanguageButton.Visibility = Visibility.Visible;
            OnboardingSuggestedLanguageText.Text = Loc.Format("Suggested from Windows: {0}", LanguageScreenNames.InList(suggestedEntry));
            AutomationProperties.SetName(OnboardingSuggestedLanguageButton, OnboardingSuggestedLanguageText.Text);
        }
        else
        {
            OnboardingSuggestedLanguageButton.Visibility = Visibility.Collapsed;
        }

        UpdateOnboardingLanguageChipsLayout(OnboardingLanguageChipsHost?.ActualWidth ?? 0);
        RefreshOnboardingLanguageList();
    }

    private static string OnboardingLanguageModels(string code) => string.Join(
        " \u00B7 ",
        new[] { SpeechModels.Parakeet, SpeechModels.CohereLarge, SpeechModels.Whisper }
            .Where(model => LanguageCatalog.IsSupported(model.Engine, code))
            .Select(model => model.Engine == FinalAsrEngine.CohereLarge ? "Cohere" : model.Name));

    // The macOS app's words for the size it suggests; any other pick keeps the model's own description.
    private static string CohereSetupPitch(FinalAsrEngine engine, WindowsSetupRecommendation rec) =>
        engine == rec.Speech.PrimaryEngine && rec.EffectiveLanguageEntry is { } language
            ? engine == FinalAsrEngine.CohereLarge
                ? Loc.Format("The most accurate way to dictate in {0}.", LanguageScreenNames.InSentence(language.Code, language.EnglishName))
                : Loc.Format("Small and quick, in {0} and 13 more languages.", LanguageScreenNames.InSentence(language.Code, language.EnglishName))
            : EnginePolishPresentation.DescribeEngine(engine).Description;

    private void RefreshOnboardingLanguageList()
    {
        EnsureOnboardingChromeBuilt();
        var query = OnboardingLanguageSearchBox.Text ?? string.Empty;
        var selectedCode = _onboarding.Choices.LanguageCode;
        if (OnboardingLanguageListView.ItemsSource is not null &&
            string.Equals(_lastLanguageQuery, query, StringComparison.Ordinal) &&
            string.Equals(_lastSelectedLanguageCode, selectedCode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var sameSearch = string.Equals(_lastLanguageQuery, query, StringComparison.Ordinal);
        _lastLanguageQuery = query;
        _lastSelectedLanguageCode = selectedCode;
        // The rows on screen are kept while the search text is the same, so choosing one redraws none of them.
        var filtered = sameSearch && OnboardingLanguageListView.ItemsSource is OnboardingLanguageRow[] shown
            ? shown
            : string.IsNullOrWhiteSpace(query)
            ? _onboardingAllLanguageRows
            : SetupLanguageMetadata.SearchPickerEntries(query)
                .Select(entry => new OnboardingLanguageRow(
                    entry.Code,
                    LanguageScreenNames.InList(entry),
                    entry.PickerSubtitle,
                    OnboardingLanguageModels(entry.Code)))
                .ToArray();

        foreach (var row in filtered)
        {
            row.IsSelected = string.Equals(row.Code, selectedCode, StringComparison.OrdinalIgnoreCase);
        }

        OnboardingLanguageListView.ContainerContentChanging -= OnboardingLanguageListView_ContainerContentChanging;
        OnboardingLanguageListView.ContainerContentChanging += OnboardingLanguageListView_ContainerContentChanging;
        // The same rows again redraws nothing, so focus and scroll stay put.
        OnboardingLanguageListView.ItemsSource = filtered;
        foreach (var row in filtered)
        {
            if (OnboardingLanguageListView.ContainerFromItem(row) is { } container)
            {
                DescribeOnboardingLanguageRow(container, row);
            }
        }

        OnboardingLanguageEmptyText.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void OnboardingLanguageListView_ContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.ItemContainer is { } container && args.Item is OnboardingLanguageRow row)
        {
            DescribeOnboardingLanguageRow(container, row);
        }
    }

    // The same two marks as the app's language window.
    private static void DescribeOnboardingLanguageRow(DependencyObject container, OnboardingLanguageRow row)
    {
        AutomationProperties.SetName(container, row.AccessibilityLabel);
        AutomationProperties.SetItemStatus(container, row.IsSelected ? Loc.T("Selected") : string.Empty);
    }

    private void DrawOnboardingSpeechPick()
    {
        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        _onboardingRecommendation = rec;
        var selectedEngine = _onboarding.Choices.SpeechEngine;
        var modelState = ModelStateFor(selectedEngine);
        var isInstalled = modelState.IsInstalled;
        var (heroTime, hardwareBadge, speedNote, title, description) = selectedEngine switch
        {
            FinalAsrEngine.Whisper => (
                rec.Speech.WhisperHeroTimeText,
                rec.Speech.WhisperHardwareBadgeText,
                rec.Speech.WhisperSpeedNote,
                Loc.T("Meet Whisper"),
                Loc.T("Multilingual accuracy covering 99+ languages and mixed-script dictation.")),
            FinalAsrEngine.Parakeet => (
                rec.Speech.ParakeetHeroTimeText,
                rec.Speech.ParakeetHardwareBadgeText,
                rec.Speech.ParakeetSpeedNote,
                Loc.T("Meet Parakeet"),
                Loc.T("Fast local speech recognition tuned for 25 European languages.")),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => (
                WindowsSetupRecommender.EstimateSpeechHeroTime(selectedEngine, BuildSetupHardwareSnapshot()),
                Loc.T("Runs on your PC"),
                Loc.T("Private local transcription in 14 languages."),
                Loc.Format("Meet {0}", SpeechModels.For(selectedEngine).Name),
                CohereSetupPitch(selectedEngine, rec)),
        };

        OnboardingSpeechHeroTimeText.Text = heroTime;
        OnboardingSpeechHeroSubtext.Text = rec.Speech.HeroSubtext;
        OnboardingSpeechHardwareBadgeText.Text = hardwareBadge;

        OnboardingSpeechPickTitle.Text = title;
        OnboardingSpeechPickDescription.Text = description;

        var sizeLabel = FormatSpeechBundleSize(selectedEngine, modelState.BundleSizeText);
        OnboardingSpeechInstallBadgeText.Text = isInstalled ? Loc.T("Already installed") : Loc.Format("{0} download", sizeLabel);
        ApplyOnboardingStyle(OnboardingSpeechInstallBadge, isInstalled ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(OnboardingSpeechInstallBadgeText, isInstalled ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");

        OnboardingSpeechPickSizeText.Text = isInstalled
            ? Loc.T("Ready on this PC (0 MB extra needed).")
            : Loc.Format("One-time download: {0}.", sizeLabel);
        OnboardingSpeechPickSpeedText.Text = speedNote;
        OnboardingSpeechPickLanguageNoteText.Text = rec.EffectiveLanguageEntry is { } entry
            ? Loc.Format("Tailored for {0}.", LanguageScreenNames.InSentence(entry.Code, entry.DisplayName))
            : Loc.T("Automatic language detection.");
    }

    private void DrawOnboardingPolishIntro()
    {
        if (OnboardingPolishDemo is not null)
        {
            OnboardingPolishDemo.ReduceMotion = !ShouldAnimateMotion();
        }
    }

    private void DrawOnboardingPolishPick()
    {
        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        _onboardingRecommendation = rec;
        var profile = _hardwareProfile ?? HardwareProfileSummary.GetCurrent();
        OnboardingPolishHardwareBadgeText.Text = profile.SummaryText;

        OnboardingPolishLowSpecCard.Visibility = rec.Polish.LowSpecPolishAdvisory
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (rec.Polish.LowSpecPolishAdvisory && !string.IsNullOrWhiteSpace(rec.Polish.SecondaryAdvisory))
        {
            OnboardingPolishLowSpecDetailText.Text = rec.Polish.SecondaryAdvisory;
        }

        var primaryId = EgOneModelCatalog.NormalizeOrDefault(rec.Polish.PrimaryModelId);
        var secondaryId = EgOneModelCatalog.NormalizeOrDefault(
            rec.Polish.SecondaryModelId ??
            (primaryId == EgOneModelCatalog.MiniId ? EgOneModelCatalog.MicroId : EgOneModelCatalog.MiniId));

        // Only what Continue keeps is ticked: nothing when polish is off or another service does it.
        var selectedEgOne = _onboarding.Choices.PolishChoice == OnboardingPolishChoiceKind.EgOne
            ? EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)
            : null;
        var isOwnSize = selectedEgOne is not null && selectedEgOne != primaryId && selectedEgOne != secondaryId;
        if (isOwnSize)
        {
            secondaryId = selectedEgOne!;
        }

        _onboardingIsUpdatingCards = true;
        try
        {
            OnboardingPolishPrimaryCard.Tag = primaryId;
            OnboardingPolishSecondaryCard.Tag = secondaryId;
            OnboardingPolishPrimaryCard.IsChecked = selectedEgOne == primaryId;
            OnboardingPolishSecondaryCard.IsChecked = selectedEgOne == secondaryId;
        }
        finally
        {
            _onboardingIsUpdatingCards = false;
        }

        ApplyOnboardingEgOneSummary(
            primaryId,
            rec.Polish.PrimaryTag,
            isAccentTag: true,
            OnboardingPolishPrimaryTitleText,
            OnboardingPolishPrimaryTagBadge,
            OnboardingPolishPrimaryTagText,
            OnboardingPolishPrimaryStatusBadge,
            OnboardingPolishPrimaryStatusText,
            OnboardingPolishPrimaryDescText,
            OnboardingPolishPrimarySpecsText);

        ApplyOnboardingEgOneSummary(
            secondaryId,
            isOwnSize ? Loc.T("Your choice")
                : string.IsNullOrWhiteSpace(rec.Polish.SecondaryTag) ? Loc.T("Smaller download")
                : rec.Polish.SecondaryTag,
            isAccentTag: !isOwnSize && rec.Polish.SecondaryPromoted,
            OnboardingPolishSecondaryTitleText,
            OnboardingPolishSecondaryTagBadge,
            OnboardingPolishSecondaryTagText,
            OnboardingPolishSecondaryStatusBadge,
            OnboardingPolishSecondaryStatusText,
            OnboardingPolishSecondaryDescText,
            OnboardingPolishSecondarySpecsText);
    }

    private void ApplyOnboardingEgOneSummary(
        string modelId,
        string tagLabel,
        bool isAccentTag,
        TextBlock titleText,
        Border tagBadge,
        TextBlock tagText,
        Border statusBadge,
        TextBlock statusText,
        TextBlock descText,
        TextBlock specsText)
    {
        var facts = EnginePolishPresentation.DescribeEgOneTier(modelId);
        var state = ResolveEgOneDisplayState(modelId);
        var installed = state.IsInstalled;
        var diskLabel = FormatEgOneBundleSize(modelId, state.BundleSizeText, facts.DefaultDiskSizeText);

        titleText.Text = facts.Title;
        tagText.Text = tagLabel;
        ApplyOnboardingStyle(tagBadge, isAccentTag ? "BrandAccentChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(tagText, isAccentTag ? "BrandAccentChipTextStyle" : "BrandNeutralChipTextStyle");

        statusText.Text = installed ? Loc.T("Installed") : Loc.Format("{0} download", diskLabel);
        ApplyOnboardingStyle(statusBadge, installed ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(statusText, installed ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");

        descText.Text = facts.Description;
        specsText.Text = $"{facts.QualityText} \u00B7 {facts.SpeedText} \u00B7 {facts.MemoryText}";
    }

    private void DrawOnboardingPolishSeeAll()
    {
        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        _onboardingRecommendation = rec;
        var profile = _hardwareProfile ?? HardwareProfileSummary.GetCurrent();
        OnboardingSeeAllHardwareBadgeText.Text = profile.SummaryText;

        var isCloudTab = _onboardingSeeAllCloudTab;
        ApplySegmentButtonState(OnboardingPolishTabLocalButton, !isCloudTab);
        ApplySegmentButtonState(OnboardingPolishTabCloudButton, isCloudTab);
        OnboardingSeeAllLocalPanel.Visibility = isCloudTab ? Visibility.Collapsed : Visibility.Visible;
        OnboardingSeeAllCloudPanel.Visibility = isCloudTab ? Visibility.Visible : Visibility.Collapsed;

        var recId = EgOneModelCatalog.NormalizeOrDefault(rec.Polish.PrimaryModelId);
        var selectedEgOne = _onboarding.Choices.PolishChoice == OnboardingPolishChoiceKind.EgOne
            ? EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId ?? recId)
            : null;

        _onboardingIsUpdatingCards = true;
        try
        {
            OnboardingSeeAllEgOneFullCard.IsChecked = !isCloudTab && selectedEgOne == EnginePolishPresentation.EgOneFullModelId;
            OnboardingSeeAllEgOneMiniCard.IsChecked = !isCloudTab && selectedEgOne == EnginePolishPresentation.EgOneMiniModelId;
            OnboardingSeeAllEgOneMicroCard.IsChecked = !isCloudTab && selectedEgOne == EnginePolishPresentation.EgOneMicroModelId;
        }
        finally
        {
            _onboardingIsUpdatingCards = false;
        }

        DrawOnboardingSeeAllEgOneCard(
            EnginePolishPresentation.EgOneFullModelId,
            recId,
            OnboardingSeeAllFullRecBadge,
            OnboardingSeeAllFullStatusBadge,
            OnboardingSeeAllFullStatusText);
        DrawOnboardingSeeAllEgOneCard(
            EnginePolishPresentation.EgOneMiniModelId,
            recId,
            OnboardingSeeAllMiniRecBadge,
            OnboardingSeeAllMiniStatusBadge,
            OnboardingSeeAllMiniStatusText);
        DrawOnboardingSeeAllEgOneCard(
            EnginePolishPresentation.EgOneMicroModelId,
            recId,
            OnboardingSeeAllMicroRecBadge,
            OnboardingSeeAllMicroStatusBadge,
            OnboardingSeeAllMicroStatusText);

        if (isCloudTab)
        {
            ApplySegmentButtonState(OnboardingCloudOpenAiButton, _onboardingCloudProvider == PolishProvider.OpenAI);
            ApplySegmentButtonState(OnboardingCloudGeminiButton, _onboardingCloudProvider == PolishProvider.Gemini);
            ApplySegmentButtonState(OnboardingCloudClaudeButton, _onboardingCloudProvider == PolishProvider.Anthropic);
            var canCheck = !string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password) ||
                _session.Provider.KeyStatus(_onboardingCloudProvider) == ApiKeyReadStatus.Found;
            OnboardingCloudCheckKeyButton.IsEnabled = canCheck;
            if (OnboardingCloudModelComboBox.ItemsSource is null)
            {
                var defaultModel = _session.Provider.SuggestedModel(_onboardingCloudProvider, OpenAiAuthMode.ApiKey, _settings.Preferences.Polish)
                    ?? GetDefaultCloudModelFallback(_onboardingCloudProvider);
                PopulateOnboardingCloudModels(_onboardingCloudProvider, new[] { defaultModel }, _onboarding.Choices.CloudModelId ?? defaultModel);
                RefreshOnboardingCloudKeyStatusText(_onboardingCloudProvider);
            }
        }
    }

    private void DrawOnboardingSeeAllEgOneCard(
        string modelId,
        string recommendedId,
        Border recBadge,
        Border statusBadge,
        TextBlock statusText)
    {
        var facts = EnginePolishPresentation.DescribeEgOneTier(modelId);
        var state = ResolveEgOneDisplayState(modelId);
        var diskLabel = FormatEgOneBundleSize(modelId, state.BundleSizeText, facts.DefaultDiskSizeText);
        recBadge.Visibility = string.Equals(modelId, recommendedId, StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
        statusText.Text = state.IsInstalled ? Loc.T("Installed") : diskLabel;
        ApplyOnboardingStyle(statusBadge, state.IsInstalled ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(statusText, state.IsInstalled ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");
    }

    private void DrawOnboardingPermissions()
    {
        var consent = WindowsMicrophoneConsent.Read();
        _onboardingMicConsent = consent;
        _onboarding.ReportMicrophone(consent);
        var rowState = PermissionRowPresentation.ForOnboardingMicrophone(_onboardingMicrophone, consent);
        OnboardingMicAllowedBadge.Visibility = rowState.ShowAllowedBadge
            ? Visibility.Visible
            : Visibility.Collapsed;
        OnboardingOpenMicSettingsButton.Content = rowState.ActionLabel;
        OnboardingOpenMicSettingsButton.Visibility = rowState.ShowActionButton
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetLiveText(OnboardingMicStatusText, rowState.StatusText);
    }

    private void DrawOnboardingKey()
    {
        var savedKey = _onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? DictationPreferences.Default.PushToTalkGesture;
        var isCapturing = _onboardingKeyCaptureSession is not null;
        OnboardingKeycapText.Text = isCapturing ? Loc.T("Press key...") : HotkeyGestureText.Readable(savedKey);
        OnboardingKeycapHintText.Text = isCapturing
            ? Loc.T("Listening for your shortcut. Press Escape to cancel.")
            : Loc.T("Click the keycap to choose your own key or mouse side button, or pick a preset below.");

        OnboardingKeycapButton.BorderBrush = ResolveWindowThemeBrush(
            isCapturing || _onboardingRehearsalKeyDown
                ? "BrandAccentBrush"
                : "BrandOnboardingKeycapBevelBrush");

        if (OnboardingKeyboardVisual is not null)
        {
            OnboardingKeyboardVisual.HotkeyGestureText = savedKey;
            OnboardingKeyboardVisual.IsPressed = _onboardingRehearsalKeyDown;
            OnboardingKeyboardVisual.IsCapturing = isCapturing;
            OnboardingKeyboardVisual.ReduceMotion = !ShouldAnimateMotion();
        }

        // What each button shows; the saved name stays in its Tag.
        OnboardingPresetCtrlWinButton.Content = HotkeyGestureText.Readable("Ctrl+Win");
        OnboardingPresetRightCtrlButton.Content = HotkeyGestureText.Readable("RightCtrl");
        OnboardingPresetAltSpaceButton.Content = HotkeyGestureText.Readable("Alt+Space");

        ApplyPresetButtonStyle(OnboardingPresetCtrlWinButton, savedKey);
        ApplyPresetButtonStyle(OnboardingPresetRightCtrlButton, savedKey);
        ApplyPresetButtonStyle(OnboardingPresetF8Button, savedKey);
        ApplyPresetButtonStyle(OnboardingPresetAltSpaceButton, savedKey);

        var activeBrush = ResolveWindowThemeBrush("BrandAccentBrush");
        var dividerBrush = ResolveWindowThemeBrush("BrandDividerBrush");
        OnboardingRehearsalHoldCard.BorderBrush = _onboardingRehearsalKeyDown || _onboardingHoldRehearsed
            ? activeBrush
            : dividerBrush;
        ApplyOnboardingStyle(OnboardingRehearsalHoldBadge, _onboardingHoldRehearsed ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(OnboardingRehearsalHoldBadgeText, _onboardingHoldRehearsed ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");
        var pressToTalk = _onboarding.RecordingMode == DictationRecordingMode.Toggle;
        OnboardingRehearsalHoldBadgeText.Text = _onboardingHoldRehearsed ? Loc.T("Tried")
            : pressToTalk ? Loc.T("Try pressing") : Loc.T("Try holding");
        OnboardingRehearsalHoldTitleText.Text = pressToTalk ? Loc.T("Press to dictate") : Loc.T("Hold to dictate");
        OnboardingRehearsalHoldDescText.Text = pressToTalk ? Loc.T("Press again to stop.") : Loc.T("Hold while you speak, then let go.");
        // A press-to-start key has no hold and no double press, so one card says it all.
        OnboardingRehearsalDoubleTapCard.Visibility = pressToTalk ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(OnboardingRehearsalHoldCard, pressToTalk ? 2 : 1);

        OnboardingRehearsalDoubleTapCard.BorderBrush = _onboardingDoubleTapRehearsed
            ? activeBrush
            : dividerBrush;
        ApplyOnboardingStyle(OnboardingRehearsalDoubleTapBadge, _onboardingDoubleTapRehearsed ? "BrandSuccessChipStyle" : "BrandNeutralChipStyle");
        ApplyOnboardingStyle(OnboardingRehearsalDoubleTapBadgeText, _onboardingDoubleTapRehearsed ? "BrandSuccessChipTextStyle" : "BrandNeutralChipTextStyle");
        OnboardingRehearsalDoubleTapBadgeText.Text = _onboardingDoubleTapRehearsed ? Loc.T("Tried") : Loc.T("Tap twice");
    }

    private void ApplyPresetButtonStyle(Button button, string activeKey)
    {
        var isMatch = button.Tag is string tag && string.Equals(tag, activeKey, StringComparison.OrdinalIgnoreCase);
        ApplyOnboardingStyle(
            button,
            isMatch ? "BrandOnboardingPresetKeyActiveStyle" : "BrandOnboardingPresetKeyStyle");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, isMatch ? Loc.T("Selected") : string.Empty);
    }

    private void DrawOnboardingGettingReady()
    {
        var speechReady = _onboarding.IsSpeechReady;
        var speechStage = _onboardingDownloadSnapshot?.Speech.Stage;
        var speechPercent = _onboardingDownloadSnapshot?.Speech.Percent ?? 0;
        // On the PC and not starting is a failure too: with no download running, nothing else would say so.
        var couldNotStart = !speechReady &&
            _onboarding.Model == SpeechModelDelivery.Installed &&
            _onboarding.Engine == SpeechEngineReadiness.Unavailable;
        var speechFailed = couldNotStart || speechStage == OnboardingDownloadStage.Failed;
        // A download the person paused, or one this app cannot make, is not "Setting up".
        var speechHeld = !speechReady && !speechFailed
            ? speechStage switch
            {
                OnboardingDownloadStage.Cancelled => Loc.T("Paused"),
                OnboardingDownloadStage.CannotDownload => Loc.T("Unavailable"),
                _ => null,
            }
            : null;
        // Arriving is "Downloading" on both rows; "Setting up" is the file being here and being started.
        var cards = DownloadCards();
        ApplyGateRowStyle(
            OnboardingGateSpeechBadge,
            OnboardingGateSpeechBadgeText,
            speechReady ? Loc.T("Ready") : speechFailed ? Loc.T("Failed") : speechHeld ?? GateWorkingWord(cards[0]),
            speechReady ? "BrandSuccessChipStyle" : speechFailed ? "BrandErrorChipStyle" : speechHeld is null ? "BrandAccentChipStyle" : "BrandWarningChipStyle",
            speechReady ? "BrandSuccessChipTextStyle" : speechFailed ? "BrandErrorChipTextStyle" : speechHeld is null ? "BrandAccentChipTextStyle" : "BrandWarningChipTextStyle");
        OnboardingGateSpeechDetailText.Text = speechReady
            ? Loc.Format("{0} is ready for dictation.", SpeechModels.For(_onboarding.Choices.SpeechEngine).Name)
            : couldNotStart
                ? Loc.T("The speech model is downloaded but could not start.")
                : _onboardingDownloadSnapshot?.Speech.WaitingForLine == true
                    ? ModelDownloadWords.ConnectionLost
                    : (_onboardingDownloadSnapshot?.Speech.StatusDetail ?? Loc.T("Preparing speech model..."));
        OnboardingGateSpeechProgress.Visibility = !speechReady && speechStage == OnboardingDownloadStage.Downloading
            ? Visibility.Visible
            : Visibility.Collapsed;
        OnboardingGateSpeechProgress.Value = Math.Clamp(speechPercent, 0, 100);

        OnboardingGatePolishRow.Visibility = _onboarding.RequiresLocalEgOne ? Visibility.Visible : Visibility.Collapsed;
        if (_onboarding.RequiresLocalEgOne)
        {
            var polishReady = _onboarding.IsPolishReadyForGate;
            var polishStage = _onboardingDownloadSnapshot?.Polish?.Stage;
            var polishPercent = _onboardingDownloadSnapshot?.Polish?.Percent ?? 0;
            // The same word for a paused download as on the speech row.
            var polishHeld = polishStage switch
            {
                OnboardingDownloadStage.Failed => Loc.T("Needs attention"),
                OnboardingDownloadStage.Cancelled => Loc.T("Paused"),
                OnboardingDownloadStage.CannotDownload => Loc.T("Unavailable"),
                _ => null,
            };
            ApplyGateRowStyle(
                OnboardingGatePolishBadge,
                OnboardingGatePolishBadgeText,
                polishReady ? Loc.T("Ready") : polishHeld ?? GateWorkingWord(cards[1]),
                polishReady ? "BrandSuccessChipStyle" : polishHeld is null ? "BrandAccentChipStyle" : "BrandWarningChipStyle",
                polishReady ? "BrandSuccessChipTextStyle" : polishHeld is null ? "BrandAccentChipTextStyle" : "BrandWarningChipTextStyle");
            OnboardingGatePolishDetailText.Text = polishReady
                ? Loc.T("Local AI polish is ready.")
                : _onboardingDownloadSnapshot?.Polish?.WaitingForLine == true
                    ? ModelDownloadWords.ConnectionLost
                    : (_onboardingDownloadSnapshot?.Polish?.StatusDetail ?? OnboardingCopy.GatePolishDownloadingNotice);
            OnboardingGatePolishProgress.Visibility = !polishReady && polishStage == OnboardingDownloadStage.Downloading
                ? Visibility.Visible
                : Visibility.Collapsed;
            OnboardingGatePolishProgress.Value = Math.Clamp(polishPercent, 0, 100);
        }

        var consent = _onboarding.MicrophoneConsent;
        var micVerified = consent == MicrophoneConsent.Allowed;
        ApplyGateRowStyle(
            OnboardingGateMicBadge,
            OnboardingGateMicBadgeText,
            micVerified ? Loc.T("Ready") : consent == MicrophoneConsent.Unknown ? Loc.T("Unverified") : Loc.T("Needs attention"),
            micVerified ? "BrandSuccessChipStyle" : "BrandWarningChipStyle",
            micVerified ? "BrandSuccessChipTextStyle" : "BrandWarningChipTextStyle");
        OnboardingGateMicDetailText.Text = consent switch
        {
            MicrophoneConsent.Allowed => Loc.T("Microphone access verified."),
            MicrophoneConsent.Unknown => Loc.T("Windows microphone access could not be verified."),
            _ => Loc.T("Turn on desktop microphone access in Windows Privacy Settings."),
        };
        OnboardingGateMicSettingsButton.Visibility = micVerified ? Visibility.Collapsed : Visibility.Visible;

        var decision = _onboarding.EvaluateGate();
        var showSlowCard = _onboardingSlowPolishCardVisible && decision == OnboardingGateDecision.WaitingWithPolishDownloading;
        OnboardingGateSlowPolishCard.Visibility = showSlowCard ? Visibility.Visible : Visibility.Collapsed;
        if (showSlowCard)
        {
            OnboardingGateSlowPolishTitleText.Text = OnboardingCopy.GateSlowPolishTitle;
            OnboardingGateSlowPolishBodyText.Text = OnboardingCopy.GateSlowPolishBody;
        }

        OnboardingGateRetryButton.Content = OnboardingCopy.GateRetryLabel(
            OnboardingCopy.OnlyPaused(GateCards(), SpeechWouldNotStart()));
        OnboardingGateRetryButton.Visibility = decision == OnboardingGateDecision.PolishFailedContinueWithout ||
            _onboarding.Model is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled ||
            couldNotStart
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private static string GateWorkingWord(SpeechModelDelivery card) =>
        card == SpeechModelDelivery.Downloading ? Loc.T("Downloading") : Loc.T("Setting up");

    private void ApplyGateRowStyle(
        Border badge,
        TextBlock text,
        string label,
        string badgeStyleKey,
        string textStyleKey)
    {
        text.Text = label;
        ApplyOnboardingStyle(badge, badgeStyleKey);
        ApplyOnboardingStyle(text, textStyleKey);
    }

    private void DrawOnboardingPractice()
    {
        var activeKey = HotkeyGestureText.Readable(
            _onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? "Ctrl+Win");
        OnboardingPracticeKeyChipText.Text = _onboarding.Choices.RecordingMode == DictationRecordingMode.Toggle
            ? Loc.Format("Press: {0}", activeKey)
            : Loc.Format("Hold: {0}", activeKey);
        OnboardingPracticeBox.PlaceholderText = OnboardingCopy.PracticePlaceholderFor(_onboarding.Choices.RecordingMode);
        OnboardingPracticePromptText.Text = SetupLanguageMetadata.GetPracticeLine(
            _onboarding.Choices.LanguageCode,
            PracticeFallbackCulture());

        OnboardingPracticeBoxFrame.BorderBrush = ResolveWindowThemeBrush(
            _onboarding.PracticeSucceeded
                ? "BrandSuccessBrush"
                : _onboarding.PracticeState == OnboardingPracticeState.Listening
                    ? "BrandAccentBrush"
                    : "BrandDividerBrush");

        var showDeferredPolish = _onboardingPolishDeferredInPractice &&
            _onboarding.PolishModel != SpeechModelDelivery.Installed;
        OnboardingPracticeDeferredPolishCard.Visibility = showDeferredPolish ? Visibility.Visible : Visibility.Collapsed;

        var showMicPicker = !_onboarding.PracticeSucceeded && _microphones.Length > 0;
        OnboardingPracticeMicRow.Visibility = showMicPicker ? Visibility.Visible : Visibility.Collapsed;
        if (showMicPicker && OnboardingPracticeMicComboBox is not null)
        {
            _onboardingIsUpdatingPracticeMic = true;
            try
            {
                if (!ReferenceEquals(OnboardingPracticeMicComboBox.ItemsSource, _microphones))
                {
                    OnboardingPracticeMicComboBox.ItemsSource = _microphones;
                }

                if (_selectedMicrophoneChoice is not null &&
                    !ReferenceEquals(OnboardingPracticeMicComboBox.SelectedItem, _selectedMicrophoneChoice))
                {
                    OnboardingPracticeMicComboBox.SelectedItem = _selectedMicrophoneChoice;
                }
            }
            finally
            {
                _onboardingIsUpdatingPracticeMic = false;
            }
        }

        OnboardingPracticeFootnote.Text = _onboarding.TakeInFlight
            ? OnboardingCopy.PracticeBusy
            : OnboardingCopy.PracticeFootnoteFor(_onboarding.Choices.RecordingMode);
        OnboardingPracticeMicrophoneButton.Visibility = _onboarding.PracticeState == OnboardingPracticeState.CannotHear
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void DrawOnboardingClosing(bool restartFilm)
    {
        if (OnboardingClosingFilm is null)
        {
            return;
        }

        var speechName = SpeechModels.For(_onboarding.Choices.SpeechEngine).Name;
        var polishName = _onboarding.Choices.PolishChoice switch
        {
            OnboardingPolishChoiceKind.EgOne => EnginePolishPresentation.DescribeEgOneTier(
                EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)).Title,
            OnboardingPolishChoiceKind.OpenAI => "OpenAI",
            OnboardingPolishChoiceKind.Claude => "Claude",
            OnboardingPolishChoiceKind.Gemini => "Gemini",
            OnboardingPolishChoiceKind.Ollama => "Ollama",
            OnboardingPolishChoiceKind.S1Mini => "S1-mini",
            _ => null,
        };
        var keyName = HotkeyGestureText.Readable(
            _onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? "Ctrl+Win");

        OnboardingClosingFilm.SpeechModelName = speechName;
        // No name for no polish: the film has its own words for that.
        OnboardingClosingFilm.PolishName = polishName;
        OnboardingClosingFilm.KeyLabel = keyName;
        OnboardingClosingFilm.KeyCap = keyName;
        OnboardingClosingFilm.PressToTalk = _onboarding.Choices.RecordingMode == DictationRecordingMode.Toggle;
        OnboardingClosingFilm.ReduceMotion = !ShouldAnimateMotion();
        // The third dot is the key's scene, and a screen reader reads its name.
        if (_onboardingClosingDotButtons.Length > 2)
        {
            AutomationProperties.SetName(_onboardingClosingDotButtons[2], Loc.Format("Scene 3 of {0}: {1}", _onboardingClosingDotButtons.Length, OnboardingClosingFilmEngine.KeyAndTalk(OnboardingClosingFilm.PressToTalk)));
        }

        if (restartFilm)
        {
            OnboardingClosingFilm.Restart();
        }

        UpdateOnboardingClosingPausePlayButton();
    }

    // With dictation on automatic, the example sentence is in the app's language. In English it follows Windows, as before.
    private static CultureInfo PracticeFallbackCulture() =>
        Loc.Language == "en" ? CultureInfo.CurrentUICulture : CultureInfo.GetCultureInfo(Loc.Language);

    private void DrawOnboardingFooter(OnboardingStep step)
    {
        var (ctaText, ctaEnabled, skipText, showSkip) = step switch
        {
            OnboardingStep.Welcome => (OnboardingCopy.WelcomePrimaryCta, true, string.Empty, false),
            OnboardingStep.PolishIntro => (Loc.T("Set up AI polish"), true, Loc.T("Skip AI polish"), true),
            OnboardingStep.Permissions => (Loc.T("Continue"), _onboarding.MicrophoneAllowed, string.Empty, false),
            OnboardingStep.GettingReady when _onboarding.CanSkipAheadDuringGate => (OnboardingCopy.GateSkipAhead, true, OnboardingCopy.GateContinueWithoutPolish, true),
            OnboardingStep.GettingReady when _onboarding.CanContinueWithoutAiPolishOnGate => (OnboardingCopy.GateContinueWithoutPolish, true, string.Empty, false),
            OnboardingStep.GettingReady => (Loc.T("Continue"), _onboarding.EvaluateGate() == OnboardingGateDecision.ReadyAutoSkip, string.Empty, false),
            OnboardingStep.Practice => (Loc.T("Continue"), _onboarding.CanFinishPractice, OnboardingCopy.PracticeSkip, _onboarding.CanSkipPractice),
            OnboardingStep.Closing => (Loc.T("Start using EnviousWispr"), true, string.Empty, false),
            _ => (Loc.T("Continue"), true, string.Empty, false),
        };

        FinishOnboardingButton.Content = ctaText;
        FinishOnboardingButton.IsEnabled = ctaEnabled;
        OnboardingSkipButton.Content = skipText;
        OnboardingSkipButton.Visibility = showSkip ? Visibility.Visible : Visibility.Collapsed;
        OnboardingFooterText.Text = OnboardingCopy.WelcomeFooterNote;
        OnboardingFooterText.Visibility = step == OnboardingStep.Welcome
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static string FormatSpeechBundleSize(FinalAsrEngine engine, string? probedLabel)
    {
        var rules = WindowsSetupRules.Current;
        var modelId = SpeechModels.For(engine).ModelId;
        var fallbackBytes = rules.SpeechCatalog.TryGetValue(modelId, out var entry) ? entry.SizeBytes : 0L;
        var fallbackLabel = entry?.SizeLabel ?? EnginePolishPresentation.DefaultBundleSizeLabel(engine);
        return SizeText.Shown(
            WindowsSetupRules.FormatDownloadLabel(
                string.IsNullOrWhiteSpace(probedLabel) ? fallbackLabel : probedLabel,
                fallbackBytes),
            Loc.Language);
    }

    private static string FormatEgOneBundleSize(string modelId, string? probedLabel, string defaultLabel)
    {
        var rules = WindowsSetupRules.Current;
        var fallbackBytes = rules.PolishCatalog.TryGetValue(modelId, out var entry) ? entry.SizeBytes : 0L;
        var raw = !string.IsNullOrWhiteSpace(probedLabel)
            ? probedLabel
            : entry?.SizeLabel ?? defaultLabel;
        return SizeText.Shown(WindowsSetupRules.FormatDownloadLabel(raw, fallbackBytes), Loc.Language);
    }

    /// <summary>One row of Setup's language list.</summary>
    /// <remarks>
    /// The row says when it changes, so choosing a language updates it in place. Copying rows into the array the list
    /// already held redrew nothing, and the tick never showed.
    /// </remarks>
    public sealed partial class OnboardingLanguageRow(string code, string displayTitle, string subtitle, string engineLabel)
        : INotifyPropertyChanged
    {
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Code { get; } = code;

        public string DisplayTitle { get; } = displayTitle;

        public string Subtitle { get; } = subtitle;

        public string EngineLabel { get; } = engineLabel;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedVisibility)));
            }
        }

        public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

        // The title shown, the spelling line where it says more than the title, the model chips, then the tick.
        public string AccessibilityLabel => string.Join(", ", new[]
        {
            DisplayTitle,
            Code is "en" or LanguageCatalog.EnglishUkCode ? Subtitle : null,
            EngineLabel.Replace(" \u00B7 ", ", ", StringComparison.Ordinal),
            IsSelected ? Loc.T("Selected") : null,
        }.Where(part => !string.IsNullOrEmpty(part)));

        // A row not yet on screen is read by this.
        public override string ToString() => AccessibilityLabel;
    }
}
