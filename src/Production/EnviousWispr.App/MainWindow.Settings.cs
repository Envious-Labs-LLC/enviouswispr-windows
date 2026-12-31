using EnviousWispr.App.Services;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Globalization.NumberFormatting;

namespace EnviousWispr.App;

/// <summary>Auto-save pipeline, settings application and publication, and theme/overlay appearance controls.</summary>
public sealed partial class MainWindow
{
    private int _selectedThemeIndex;
    private int _selectedOverlayPositionIndex;
    private int _warmMicrophonePolicyIndex = SettingsPresenter.WarmMicrophonePolicyIndex(DictationPreferences.Default.WarmMicrophonePolicy);
    private int _otherAudioBehaviorIndex = SettingsPresenter.OtherAudioBehaviorIndex(UserPreferences.Default.OtherAudioBehavior);
    private RecordingPillDesign _lastWithoutWordsPillDesign = RecordingPillDesign.Classic;

    /// <summary>Auto-saves settings changes quietly whenever a control is updated. True when it was saved.</summary>
    private async Task<bool> TriggerAutoSaveAsync()
    {
        if (_isApplyingSettings || _isRefreshingMicrophones || _keybindCaptureSession is not null)
        {
            return false;
        }

        // RAW, INCLUDING "NOTHING SELECTED": the indices go across as -1 when no choice is selected
        // and the sound pairing as null when none is, so what a missing choice means is the
        // presenter's decision too, not this handler's.
        var dictation = _settings.Preferences.Dictation;
        var prefs = _settings.Preferences;
        var obs = _settings.Observability ?? ObservabilityPreferences.Default;
        var selectedProviderIndex = RawSelectedIndexOf(PolishProviderChoices);
        var selectedProvider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var selectedPolishModelForSave = selectedProvider == PolishProvider.EgOne
            ? EnginePolishPresentation.NormalizeEgOneModelId(_selectedEgOneModelId)
            : selectedProvider == PolishProvider.S1Mini
            ? EnviousWispr.Core.Polish.EgOneModelCatalog.S1MiniId
            : _selectedPolishModelId;
        var wordCorrectionEnabled = DictionaryEnabledToggle?.IsOn ?? dictation.WordCorrectionEnabled;
        var hasPillCards = CapsulePillButton is not null || LevelRailPillButton is not null || ReadingWellPillButton is not null;
        var hasLivePreviewEngineCards = LivePreviewParakeetEngineCard is not null || LivePreviewWhisperEngineCard is not null;
        var input = new GeneralSettingsInput(
            ChangeHotkeyButton?.Shortcut ?? dictation.PushToTalkGesture,
            ChangeCancelHotkeyButton?.Shortcut ?? dictation.CancelGesture,
            ChangeQuickAddHotkeyButton?.Shortcut ?? dictation.QuickAddGesture,
            SpeechModels.PositionOf(SelectedFinalEngine()),
            wordCorrectionEnabled,
            FillerRemovalToggle?.IsOn ?? dictation.FillerRemovalEnabled,
            EmojiFormatterToggle?.IsOn ?? dictation.EmojiFormatterEnabled,
            SpokenPunctuationToggle?.IsOn ?? dictation.SpokenPunctuationEnabled,
            _selectedWhisperLanguage,
            EnglishSpellingComboBox is not null
                ? EnglishSpellingComboBox.SelectedIndex
                : (int)dictation.EnglishSpelling,
            _recordingModeIndex,
            EscapeRecoveryToggle?.IsOn ?? dictation.EscapeRecoveryEnabled,
            AutoStopToggle?.IsOn ?? dictation.AutoStopEnabled,
            AutoStopSecondsBox?.Value ?? dictation.AutoStopSilenceSeconds,
            selectedProviderIndex,
            selectedPolishModelForSave,
            OllamaEndpointTextBox?.Text ?? (prefs.Polish.OllamaEndpoint ?? string.Empty),
            HistoryEnabledToggle?.IsOn ?? prefs.History.IsEnabled,
            RetentionDaysComboBox is not null
                ? SelectedRetentionDays()
                : prefs.History.RetentionDays,
            _selectedThemeIndex,
            LivePreviewToggle?.IsOn ?? prefs.LivePreviewEnabled,
            _selectedOverlayPositionIndex,
            hasPillCards
                ? PillDesignWithoutWordsFromControls() == RecordingPillDesign.LevelRail
                : _lastWithoutWordsPillDesign == RecordingPillDesign.LevelRail,
            PlayRecordingSoundsToggle?.IsOn ?? prefs.PlayRecordingSounds,
            SelectedRecordingSoundPairing(),
            CopyInsteadOfPasteToggle?.IsOn ?? prefs.CopyInsteadOfPaste,
            LocalDiagnosticsToggle?.IsOn ?? obs.LocalDiagnosticsEnabled,
            DiagnosticRetentionDaysBox?.Value ?? obs.DiagnosticRetentionDays,
            ShareUsageMetricsToggle?.IsOn ?? obs.ShareAnonymousTelemetry,
            TelemetryAvailable: true,
            ChangePasteLastHotkeyButton?.Shortcut ?? dictation.PasteLastGesture,
            ChangeCopyLastHotkeyButton?.Shortcut ?? dictation.CopyLastGesture,
            CasualModeToggle?.IsOn ?? dictation.CasualModeEnabled,
            hasLivePreviewEngineCards ? SelectedLivePreviewEngineIndex() : (int)prefs.LivePreviewEngine,
            SendCrashReportsToggle?.IsOn ?? obs.SendCrashReports,
            EgOneModelId: _selectedEgOneModelId,
            PolishUnloadPolicyIndex: EgOneUnloadPolicyComboBox?.SelectedIndex
                ?? SettingsPresenter.PolishUnloadPolicyIndex(prefs.Polish.UnloadPolicy),
            ReturnToStartWindow: ReturnToStartWindowToggle?.IsOn
                ?? (prefs.PasteTargetMode == PasteTargetMode.WhereDictationStarted),
            LearnFromEdits: LearnFromEditsToggle?.IsOn ?? dictation.LearnFromEditsEnabled,
            FixLearnedWords: FixLearnedWordsToggle?.IsOn ?? dictation.FixLearnedWordsEnabled,
            SmartInsertionEnabled: SmartInsertionToggle?.IsOn ?? prefs.SmartInsertionEnabled,
            ScreenAwarenessEnabled: ScreenAwarenessToggle?.IsOn ?? prefs.ScreenAwarenessEnabled,
            WarmMicrophonePolicyIndex: _warmMicrophonePolicyIndex,
            SilentMicWarningsEnabled: SilentMicWarningsToggle?.IsOn ?? dictation.SilentMicWarningsEnabled,
            OtherAudioBehaviorIndex: _otherAudioBehaviorIndex,
            // The saved value while the page shows nothing new, so opening the page changes no setting.
            S1Control: SelectedS1Control() is { } shown && shown != (prefs.Polish.S1Control ?? EnviousWispr.Core.Polish.S1ControlSettings.Default)
                ? shown
                : prefs.Polish.S1Control,
            OpenAiFasterPolish: _openAiFasterPolish,
            AnthropicFasterPolish: _anthropicFasterPolish,
            SpokenPunctuationStartWords: _spokenPunctuationStartWords,
            EnglishPeriodWordEnabled: _englishPeriodWordEnabled,
            RecordUnpolishedShortcut: ChangeRecordUnpolishedHotkeyButton?.Shortcut ?? dictation.RecordUnpolishedGesture,
            RecordTranslateShortcut: ChangeRecordTranslateHotkeyButton?.Shortcut ?? dictation.RecordTranslateGesture,
            TranslationTargetLanguage: (RecordTranslateLanguageComboBox?.SelectedItem as EnviousWispr.Core.Dictation.DictationTranslationTarget)?.Code
                ?? dictation.TranslationTargetLanguage,
            OpenAiAuthMode: _openAiAuthMode,
            RemoteDesktopPasteModeIndex: RemoteDesktopPasteModeComboBox is not null
                ? RemoteDesktopPasteModeComboBox.SelectedIndex
                : SettingsPresenter.RemoteDesktopPasteModeIndex(prefs.RemoteDesktopPasteMode),
            ExcludeDictationsFromClipboardHistory: ExcludeFromClipboardHistoryToggle?.IsOn ?? prefs.ExcludeDictationsFromClipboardHistory,
            ShowTrayUpdateAlert: ShowTrayUpdateAlertToggle?.IsOn ?? prefs.ShowTrayUpdateAlert,
            ShowBluetoothTips: ShowBluetoothTipsToggle?.IsOn ?? prefs.ShowBluetoothTips,
            // In a website copy that switch is AppSettings.InstallWebsiteUpdatesAutomatically; the Store's choice stays.
            InstallUpdatesAutomatically: _installOrigin.UpdatesFromWebsite()
                ? prefs.InstallUpdatesAutomatically
                : InstallUpdatesAutomaticallyToggle?.IsOn ?? prefs.InstallUpdatesAutomatically);

        var putBack = _controlsPutBack;
        var outcome = await _session.Settings.SaveGeneralAsync(input).ConfigureAwait(true);
        if (outcome.Save is { Saved: false } refused)
        {
            ShowSettingsRefusal(refused.Refusal!.Value);
            return false;
        }

        // EVERYTHING THAT COULD BE STORED WAS, so it applies before the shortcut is complained about.
        PublishSettings();
        if (outcome.Theme.HasValue)
        {
            ApplyTheme(outcome.Theme.Value);
        }

        switch (outcome.Status)
        {
            case GeneralSaveStatus.InvalidShortcut:
                ShowMessage(GeneralSaveOutcome.InvalidShortcutTitle, GeneralSaveOutcome.InvalidShortcutMessage, InfoBarSeverity.Error);
                (outcome.InvalidField switch
                {
                    GeneralShortcutField.RecordUnpolished => ChangeRecordUnpolishedHotkeyButton,
                    GeneralShortcutField.RecordTranslate => ChangeRecordTranslateHotkeyButton,
                    GeneralShortcutField.Cancel => ChangeCancelHotkeyButton,
                    GeneralShortcutField.QuickAdd => ChangeQuickAddHotkeyButton,
                    GeneralShortcutField.PasteLast => ChangePasteLastHotkeyButton,
                    GeneralShortcutField.CopyLast => ChangeCopyLastHotkeyButton,
                    _ => ChangeHotkeyButton,
                })?.Focus(FocusState.Programmatic);
                break;
            case GeneralSaveStatus.OverlappingShortcuts:
                ShowMessage(GeneralSaveOutcome.OverlappingShortcutsTitle, outcome.Overlap ?? string.Empty, InfoBarSeverity.Error);
                RefreshKeybindConflicts();
                break;
            case GeneralSaveStatus.Saved:
                // The shortcuts are right again, so a message that says they are not has had its day.
                if (OperationInfoBar.Title == GeneralSaveOutcome.InvalidShortcutTitle || OperationInfoBar.Title == GeneralSaveOutcome.OverlappingShortcutsTitle)
                {
                    OperationInfoBar.IsOpen = false;
                }

                break;
        }

        // An earlier save was refused while this one waited, and redrew the controls without what this one kept.
        if (putBack != _controlsPutBack)
        {
            PutControlsBackToSaved();
        }

        return true;
    }

    private bool _polishChoicesWired;

    private void WireDictionaryPageAutoSave()
    {
        if (LearnFromEditsToggle is not null)
        {
            LearnFromEditsToggle.Toggled += (_, _) =>
            {
                RefreshLearnMemoryUi();
                _ = TriggerAutoSaveAsync();
            };
        }

        if (FixLearnedWordsToggle is not null)
        {
            FixLearnedWordsToggle.Toggled += (_, _) =>
            {
                RefreshLearnMemoryUi();
                _ = TriggerAutoSaveAsync();
            };
        }
    }

    private Dictionary<string, string>? _spokenPunctuationStartWords;
    private bool _englishPeriodWordEnabled = true;
    private bool _isConfigureSpokenPunctuationOpen;

    private static Dictionary<string, string>? CloneStartWordOverrides(
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (SpokenPunctuationRules.NormalizeStartWordOverrides(overrides) is not { } normalized)
        {
            return null;
        }

        return new Dictionary<string, string>(normalized, StringComparer.Ordinal);
    }

    internal async void ConfigureSpokenPunctuationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConfigureSpokenPunctuationOpen || _session.Closing || WindowRoot?.XamlRoot is null)
        {
            return;
        }

        _isConfigureSpokenPunctuationOpen = true;
        try
        {
            var editor = new SpokenPunctuationEditorPresentation(
                _spokenPunctuationStartWords,
                _englishPeriodWordEnabled,
                _selectedWhisperLanguage);
            await SpokenPunctuationConfigureDialog.ShowAsync(
                WindowRoot.XamlRoot,
                editor,
                () =>
                {
                    _spokenPunctuationStartWords = CloneStartWordOverrides(editor.CurrentOverrides);
                    _englishPeriodWordEnabled = editor.EnglishPeriodWordEnabled;
                    _ = TriggerAutoSaveAsync();
                },
                TryShowContentDialogAsync).ConfigureAwait(true);
        }
        finally
        {
            _isConfigureSpokenPunctuationOpen = false;
        }
    }

    private void EnsureEngineSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureEngineSectionView(out var created);
        if (created) HydrateEngineSection();
    }

    private void EnsureMicrophoneSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureMicrophoneSectionView(out var created);
        if (created)
        {
            HydrateMicrophoneSection();
            ReplayMicrophoneDevicesSnapshot();
        }
    }

    private void EnsureLivePreviewSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureLivePreviewSectionView(out var created);
        if (created) HydrateLivePreviewSection();
    }

    private void EnsurePillSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsurePillSectionView(out var created);
        if (created) HydratePillSection();
    }

    private void EnsureChimesSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureChimesSectionView(out var created);
        if (created || !_chimeCardsInitialized)
        {
            InitializeChimeCards();
            if (created) HydrateChimesSection();
            foreach (var button in _chimePlayButtons.Values)
            {
                button.IsEnabled = _currentOverlayState != DictationOverlayState.Recording;
            }
        }
    }

    private void EnsureClipboardSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureClipboardSectionView(out var created);
        if (created) HydrateClipboardSection();
    }

    private void EnsureKeybindsSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureKeybindsSectionView(out var created);
        if (created)
        {
            WireShortcutFieldFocusHandlers();
            HydrateKeybindsSection();
        }
    }

    private void EnsureAiPolishSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAiPolishSectionView(out var created);
        if (created)
        {
            if (PolishProviderComboBox is not null)
            {
                PolishProviderComboBox.ItemsSource = PolishProviderChoices;
                PolishProviderComboBox.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(ChoiceListKeyDown), handledEventsToo: true);
            }
            HydrateAiPolishSection();
        }
    }

    private void EnsureAppAppearanceSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAppAppearanceSectionView(out var created);
        if (created)
        {
            HydrateAppAppearanceSection();
            ReplayStartupRegistrationSnapshot();
        }
    }

    private void EnsureAppPermissionsSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAppPermissionsSectionView(out var created);
        if (created && _latestMicrophoneReadiness is { } readiness)
        {
            ApplyMicrophoneReadinessToControls(readiness, _latestMicrophoneConsent);
        }
    }

    private void EnsureAppPrivacySectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAppPrivacySectionView(out var created);
        if (created) HydrateAppPrivacySection();
    }

    private void EnsureAppRecordingsSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAppRecordingsSectionView(out var created);
        if (created) HydrateAppRecordingsSection();
    }

    private void EnsureAppBackupSectionReady()
    {
        EnsureSettingsPageLoaded();
        _settingsPageView?.EnsureAppBackupSectionView(out _);
    }

    private void EnsureAppUpdatesLicensesSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureAppUpdatesLicensesSectionView(out var created);
        if (created)
        {
            HydrateAppUpdatesLicensesSection();
            ReplayUpdateSnapshot();
        }
    }

    private void EnsureDiagnosticsSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null) return;
        _settingsPageView.EnsureDiagnosticsSectionView(out var created);
        if (created)
        {
            if (DiagnosticRetentionDaysBox is not null)
            {
                DiagnosticRetentionDaysBox.NumberFormatter = new DecimalFormatter
                {
                    FractionDigits = 0,
                    IsDecimalPointAlwaysDisplayed = false,
                    IsGrouped = false,
                    NumberRounder = new IncrementNumberRounder
                    {
                        Increment = 1,
                        RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp,
                    },
                };
            }
            InitializePillPreview();
            HydrateDiagnosticsSection();
            ReplayDiagnosticsSnapshot();
        }
    }

    /// <summary>A shortcut that stops being the focused one stops listening, unless only the window lost the focus.</summary>
    private void WireShortcutFieldFocusHandlers()
    {
        if (ChangeHotkeyButton is null) return;
        foreach (var field in new[] { ChangeHotkeyButton!, ChangeRecordUnpolishedHotkeyButton!, ChangeRecordTranslateHotkeyButton!, ChangeCancelHotkeyButton!, ChangeQuickAddHotkeyButton!, ChangePasteLastHotkeyButton!, ChangeCopyLastHotkeyButton! })
        {
            field.LostFocus += (_, _) =>
            {
                if (!ReferenceEquals(field, _capturingField))
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    var focused = Content?.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
                    if (ReferenceEquals(field, _capturingField) && !ReferenceEquals(focused, field))
                    {
                        CancelKeybindCapture();
                    }
                });
            };
        }
    }

    private void ReplayMicrophoneDevicesSnapshot()
    {
        if (_microphones.Length > 0 && MicrophoneComboBox is not null)
        {
            _isRefreshingMicrophones = true;
            try
            {
                MicrophoneComboBox.ItemsSource = _microphones;
                MicrophoneComboBox.SelectedItem = _selectedMicrophoneChoice ?? _microphones[0];
            }
            finally { _isRefreshingMicrophones = false; }
        }
        if (_latestMicrophoneReadiness is { } readiness) ApplyMicrophoneReadinessToControls(readiness, _latestMicrophoneConsent);
        RefreshMicrophoneInputChannelUi();
        RefreshMicrophonePassedOverNote();
        RefreshFastBluetoothRows();
    }

    private void ReplayStartupRegistrationSnapshot()
    {
        if (_startupOperationInProgress) SetStartupRegistrationInProgress();
        else if (_latestStartupRegistration is { } startupResult) SetStartupRegistration(startupResult);
    }

    private void ReplayUpdateSnapshot()
    {
        ShowDirectDownloadUpdateSource();
        if (_updateInstallInProgress) SetUpdateInstallInProgress();
        else if (_updateCheckInProgress) SetUpdateCheckInProgress();
        else if (_latestUpdateResult is { } updateResult) SetUpdateStatus(updateResult);
        else
        {
            if (UpdateStatusText is not null)
            {
                SetLiveText(UpdateStatusText, UpdateSourcePresentation.InstalledSentence(_installOrigin, _installedVersionDisplay));
            }
            if (CheckForUpdatesButton is not null) CheckForUpdatesButton.IsEnabled = CanUpdate;
        }
    }

    private void ReplayDiagnosticsSnapshot()
    {
        if (RunSetupAgainButton is not null) RunSetupAgainButton.IsEnabled = !_dictationActive;
        if (_hasSpeedCheckResult) SetSpeedCheckResult(_latestSpeedCheckSummary);
        else SetSpeedCheckAvailability(_currentOverlayState != DictationOverlayState.Recording);
    }

    private void WirePolishProviderChoicesAutoSave()
    {
        if (_polishChoicesWired)
        {
            return;
        }

        _polishChoicesWired = true;
        foreach (var choice in PolishProviderChoices)
        {
            choice.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(SelectableChoiceOption.IsSelected) && ((SelectableChoiceOption)s!).IsSelected)
                {
                    _ = TriggerAutoSaveAsync();
                    UpdateHistoryStatusCards();
                }
            };
        }
    }

    private void HydrateEngineSection()
    {
        if (AutoStopSecondsBox is not null)
        {
            AutoStopSecondsBox.NumberFormatter = new DecimalFormatter
            {
                IntegerDigits = 1,
                FractionDigits = 0,
                IsDecimalPointAlwaysDisplayed = false,
                IsGrouped = false,
                NumberRounder = new IncrementNumberRounder
                {
                    Increment = 0.01,
                    RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp,
                },
            };
            AutoStopSecondsBox.ValueChanged += (_, _) =>
            {
                UpdateAutoStopDurationDisplay();
                _ = TriggerAutoSaveAsync();
            };
        }

        if (FillerRemovalToggle is not null) FillerRemovalToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (EmojiFormatterToggle is not null) EmojiFormatterToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (SpokenPunctuationToggle is not null) SpokenPunctuationToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (CasualModeToggle is not null) CasualModeToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (EnglishSpellingComboBox is not null)
        {
            EnglishSpellingComboBox.SelectionChanged += (_, _) =>
            {
                RefreshLanguageControls();
                _ = TriggerAutoSaveAsync();
            };
        }

        WithApplyingSettings(() => ApplySettingsToEngineSectionCore());
        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        if (!string.IsNullOrEmpty(_latestSpeechEngineNotice) || _graphicsMemoryNotice.Length > 0)
        {
            ShowSpeechEngineNotice(_latestSpeechEngineNotice ?? string.Empty);
        }
    }

    private void HydrateMicrophoneSection()
    {
        if (MicrophoneComboBox is not null)
        {
            MicrophoneComboBox.SelectionChanged += (_, _) =>
            {
                // REFILLING THE LIST IS NOT A PICK (#649): it passes through "nothing selected".
                if (_isRefreshingMicrophones || MicrophoneComboBox.SelectedItem is not MicrophoneChoice picked)
                {
                    return;
                }

                _selectedMicrophoneChoice = picked;
                RefreshMicrophoneInputChannelUi();
                if (!_isApplyingSettings)
                {
                    _ = SaveMicrophoneChoiceAsync(picked.Id);
                }
            };
        }

        if (MicrophoneInputChannel1Button is not null) MicrophoneInputChannel1Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(0);
        if (MicrophoneInputChannel2Button is not null) MicrophoneInputChannel2Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(1);
        if (MicrophoneInputChannel3Button is not null) MicrophoneInputChannel3Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(2);
        if (MicrophoneInputChannel4Button is not null) MicrophoneInputChannel4Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(3);
        if (MicrophoneInputChannel5Button is not null) MicrophoneInputChannel5Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(4);
        if (MicrophoneInputChannel6Button is not null) MicrophoneInputChannel6Button.Click += (_, _) => _ = SelectMicrophoneInputChannelAsync(5);
        if (MicrophoneInputChannelComboBox is not null)
        {
            MicrophoneInputChannelComboBox.SelectionChanged += (_, _) =>
            {
                if (_isApplyingSettings || _isRefreshingMicrophones || _isRefreshingInputChannel)
                {
                    return;
                }

                if (MicrophoneInputChannelComboBox.SelectedItem is InputChannelChoice choice)
                {
                    _ = SelectMicrophoneInputChannelAsync(choice.ChannelIndex);
                }
            };
        }

        if (OtherAudioContinueSegmentButton is not null) OtherAudioContinueSegmentButton.Click += (_, _) => SetOtherAudioBehaviorSelection(0, triggerSave: true);
        if (OtherAudioLowerSegmentButton is not null) OtherAudioLowerSegmentButton.Click += (_, _) => SetOtherAudioBehaviorSelection(1, triggerSave: true);
        if (OtherAudioMuteSegmentButton is not null) OtherAudioMuteSegmentButton.Click += (_, _) => SetOtherAudioBehaviorSelection(2, triggerSave: true);
        if (OtherAudioPauseSegmentButton is not null) OtherAudioPauseSegmentButton.Click += (_, _) => SetOtherAudioBehaviorSelection(3, triggerSave: true);
        if (MicReadinessOffSegmentButton is not null) MicReadinessOffSegmentButton.Click += (_, _) => SetWarmMicrophonePolicySelection(0, triggerSave: true);
        if (MicReadiness10sSegmentButton is not null) MicReadiness10sSegmentButton.Click += (_, _) => SetWarmMicrophonePolicySelection(1, triggerSave: true);
        if (MicReadiness30sSegmentButton is not null) MicReadiness30sSegmentButton.Click += (_, _) => SetWarmMicrophonePolicySelection(2, triggerSave: true);
        if (MicReadiness60sSegmentButton is not null) MicReadiness60sSegmentButton.Click += (_, _) => SetWarmMicrophonePolicySelection(3, triggerSave: true);
        if (MicReadinessAlwaysSegmentButton is not null) MicReadinessAlwaysSegmentButton.Click += (_, _) => SetWarmMicrophonePolicySelection(4, triggerSave: true);
        if (SilentMicWarningsToggle is not null) SilentMicWarningsToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (ShowBluetoothTipsToggle is not null) ShowBluetoothTipsToggle.Toggled += (_, _) => _ = SaveShowBluetoothTipsAsync();

        WithApplyingSettings(() => ApplySettingsToMicrophoneSectionCore());
    }

    private void HydrateLivePreviewSection()
    {
        if (LivePreviewToggle is not null)
        {
            LivePreviewToggle.Toggled += (_, _) =>
            {
                RefreshLivePreviewSectionPresentation();
                _ = TriggerAutoSaveAsync();
            };
        }

        WithApplyingSettings(() => ApplySettingsToLivePreviewSectionCore());
    }

    private void HydratePillSection() =>
        WithApplyingSettings(() => ApplySettingsToPillSectionCore());

    private void HydrateChimesSection()
    {
        if (PlayRecordingSoundsToggle is not null)
        {
            PlayRecordingSoundsToggle.Toggled += (_, _) =>
            {
                UpdateChimeCardsVisuals();
                _ = TriggerAutoSaveAsync();
            };
        }

        WithApplyingSettings(() => ApplySettingsToChimesSectionCore());
    }

    private void HydrateClipboardSection()
    {
        if (CopyInsteadOfPasteToggle is not null)
        {
            CopyInsteadOfPasteToggle.Toggled += (_, _) =>
            {
                UpdateClipboardPasteRowsAvailability();
                _ = TriggerAutoSaveAsync();
            };
        }
        if (ReturnToStartWindowToggle is not null) ReturnToStartWindowToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (SmartInsertionToggle is not null) SmartInsertionToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (ScreenAwarenessToggle is not null)
        {
            ScreenAwarenessToggle.Toggled += (_, _) =>
            {
                UpdateClipboardPasteRowsAvailability();
                _ = TriggerAutoSaveAsync();
            };
        }
        if (ScreenAddSkippedAppButton is not null) ScreenAddSkippedAppButton.Click += (_, _) => _ = AddScreenSkippedAppAsync();
        if (ExcludeFromClipboardHistoryToggle is not null) ExcludeFromClipboardHistoryToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (RemoteDesktopPasteModeComboBox is not null) RemoteDesktopPasteModeComboBox.SelectionChanged += (_, _) => _ = TriggerAutoSaveAsync();

        WithApplyingSettings(() => ApplySettingsToClipboardSectionCore());
    }

    private void HydrateKeybindsSection()
    {
        if (EscapeRecoveryToggle is not null) EscapeRecoveryToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (RecordTranslateLanguageComboBox is not null) RecordTranslateLanguageComboBox.SelectionChanged += (_, _) => _ = TriggerAutoSaveAsync();

        WithApplyingSettings(() => ApplySettingsToKeybindsSectionCore());
    }

    private void HydrateAiPolishSection()
    {
        if (FasterPolishToggle is not null)
        {
            FasterPolishToggle.Toggled += (_, _) => HandleFasterPolishToggleChanged();
        }

        WithApplyingSettings(() => ApplySettingsToAiPolishSectionCore());
        if (!string.IsNullOrEmpty(_latestEgOneNotice))
        {
            ShowEgOneNotice(_latestEgOneNotice);
        }

        if (OllamaNoticeText is not null)
        {
            var effectiveNotice = HistoryPlaybackPresentation.ResolveOllamaNoticeDisplay(
                _ollamaPolishNotice,
                _lastOllamaModelsNotice);
            SetLiveRegion(
                OllamaNoticeText,
                effectiveNotice ?? string.Empty,
                effectiveNotice is null ? Visibility.Collapsed : Visibility.Visible);
        }

        if (ApiKeyPasswordBox is not null)
        {
            ApiKeyPasswordBox.Password = string.Empty;
        }

        RefreshApiKeyStatus();
        _ = RefreshPolishModelChoicesAsync(
            _settings.Preferences.Polish.Provider,
            chooseDefault: false);
    }

    private void HydrateAppAppearanceSection() =>
        WithApplyingSettings(() => ApplySettingsToAppAppearanceSectionCore());

    private void HydrateAppPrivacySection()
    {
        if (ShareUsageMetricsToggle is not null)
        {
            ShareUsageMetricsToggle.Toggled += (_, _) =>
            {
                if (!_isApplyingSettings)
                {
                    NotifyFileImportUsageMetricsToggle(ShareUsageMetricsToggle.IsOn);
                }

                _ = TriggerAutoSaveAsync();
            };
        }

        if (SendCrashReportsToggle is not null)
        {
            SendCrashReportsToggle.Toggled += (_, _) =>
            {
                UpdateDiagnosticsStatusText(SendCrashReportsToggle.IsOn);
                _ = TriggerAutoSaveAsync();
            };
        }

        WithApplyingSettings(() => ApplySettingsToAppPrivacySectionCore());
    }

    private void HydrateAppRecordingsSection()
    {
        if (HistoryEnabledToggle is not null) HistoryEnabledToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (RetentionDaysComboBox is not null) RetentionDaysComboBox.SelectionChanged += (_, _) => _ = ChangeHistoryKeepTimeAsync();

        WithApplyingSettings(() => ApplySettingsToAppRecordingsSectionCore());
        RefreshRecordingsStorageUi();
    }

    /// <summary>A shorter keep time deletes History, so it is counted and asked about before it is saved. Ref: #651.</summary>
    private async Task ChangeHistoryKeepTimeAsync()
    {
        if (_isApplyingSettings)
        {
            return;
        }

        var kept = _settings.Preferences.History.RetentionDays;
        var chosen = (int)SelectedRetentionDays();
        var shorter = RetentionDays.Shortens(kept, chosen);
        if (shorter)
        {
            // The list goes back first: a save made by another control meanwhile must not carry the new time.
            ShowKeepTime(kept);
            if (!await ConfirmShorterKeepTimeAsync(chosen).ConfigureAwait(true))
            {
                return;
            }

            ShowKeepTime(chosen);
        }

        await TriggerAutoSaveAsync().ConfigureAwait(true);
        if (shorter)
        {
            // What the question counted goes now, not at the next dictation.
            await NotifyHistoryChangedAsync().ConfigureAwait(true);
        }
    }

    private void ShowKeepTime(int days) => WithApplyingSettings(() =>
        RetentionDaysComboBox.SelectedItem = RetentionDaysComboBox.Items
            .OfType<HistoryRetentionOption>()
            .FirstOrDefault(option => option.Days == days));

    /// <summary>True when the keep time may be shortened: nothing would be deleted, or the person said so.</summary>
    private async Task<bool> ConfirmShorterKeepTimeAsync(int days)
    {
        var removal = await _session.History.CountOlderThanAsync(days).ConfigureAwait(true);
        if (removal is { Entries: 0 })
        {
            return true;
        }

        var (title, body) = HistoryRetentionChoices.ShorterKeepTimeQuestion(days, removal);
        return await ConfirmAsync(title, body, Loc.T("Apply"), Loc.T("Cancel")).ConfigureAwait(true);
    }

    private void HydrateAppUpdatesLicensesSection()
    {
        if (InstallUpdatesAutomaticallyToggle is not null)
        {
            InstallUpdatesAutomaticallyToggle.Toggled += (_, _) => _ = SaveInstallUpdatesAutomaticallyAsync();
        }
        if (ShowTrayUpdateAlertToggle is not null)
        {
            ShowTrayUpdateAlertToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        }

        WithApplyingSettings(() => ApplySettingsToAppUpdatesLicensesSectionCore());
        if (BuildInfoText is not null)
        {
            BuildInfoText.Text = _buildInfoText;
        }
    }

    private void HydrateDiagnosticsSection()
    {
        if (LocalDiagnosticsToggle is not null) LocalDiagnosticsToggle.Toggled += (_, _) => _ = TriggerAutoSaveAsync();
        if (DiagnosticRetentionDaysBox is not null) DiagnosticRetentionDaysBox.ValueChanged += (_, _) => _ = TriggerAutoSaveAsync();

        WithApplyingSettings(() => ApplySettingsToDiagnosticsSectionCore());
    }

    private void WithApplyingSettings(Action action)
    {
        var previous = _isApplyingSettings;
        _isApplyingSettings = true;
        try
        {
            action();
        }
        finally
        {
            _isApplyingSettings = previous;
        }
    }

    /// <summary>Applies a theme the moment it is chosen, and keeps it.</summary>
    /// <remarks>
    /// THIS USED TO APPLY WITHOUT SAVING, WHICH IS THE WORST OF THE TWO WAYS TO GET IT WRONG. The
    /// window went light instantly, which is the strongest possible signal to a user that their
    /// choice took, and then it came back as System on the next launch. Every other unsaved-settings
    /// bug at least announces itself by doing nothing.
    /// It was invisible to tests because both halves worked: saving a theme round-tripped, and
    /// choosing a theme repainted the window. Nothing connected them, and a gap between two passing
    /// tests is not a failure inside either.
    /// </remarks>
    internal void SystemThemeSegmentButton_Click(object sender, RoutedEventArgs e) =>
        SetThemeSelection(0, triggerSave: true);

    internal void LightThemeSegmentButton_Click(object sender, RoutedEventArgs e) =>
        SetThemeSelection(1, triggerSave: true);

    internal void DarkThemeSegmentButton_Click(object sender, RoutedEventArgs e) =>
        SetThemeSelection(2, triggerSave: true);

    private void SetThemeSelection(int index, bool triggerSave)
    {
        var normalized = Math.Clamp(index, 0, 2);
        _selectedThemeIndex = normalized;
        UpdateThemeSegmentButtons();
        ApplyTheme(ThemeFromIndex(normalized));

        if (triggerSave && !_isApplyingSettings && _settings is not null)
        {
            _ = PersistAppearanceChoicesAsync();
        }
    }

    private void UpdateThemeSegmentButtons()
    {
        ApplySegmentButtonState(SystemThemeSegmentButton, _selectedThemeIndex == 0);
        ApplySegmentButtonState(LightThemeSegmentButton, _selectedThemeIndex == 1);
        ApplySegmentButtonState(DarkThemeSegmentButton, _selectedThemeIndex == 2);
    }

    private void SetWarmMicrophonePolicySelection(int index, bool triggerSave)
    {
        _warmMicrophonePolicyIndex = Math.Clamp(index, 0, 4);
        UpdateMicReadinessSegmentButtons();

        if (triggerSave && !_isApplyingSettings && _settings is not null)
        {
            _ = TriggerAutoSaveAsync();
        }
    }

    private void UpdateMicReadinessSegmentButtons()
    {
        if (MicReadinessOffSegmentButton is null)
        {
            return;
        }

        ApplySegmentButtonState(MicReadinessOffSegmentButton, _warmMicrophonePolicyIndex == 0);
        ApplySegmentButtonState(MicReadiness10sSegmentButton, _warmMicrophonePolicyIndex == 1);
        ApplySegmentButtonState(MicReadiness30sSegmentButton, _warmMicrophonePolicyIndex == 2);
        ApplySegmentButtonState(MicReadiness60sSegmentButton, _warmMicrophonePolicyIndex == 3);
        ApplySegmentButtonState(MicReadinessAlwaysSegmentButton, _warmMicrophonePolicyIndex == 4);
        if (MicReadinessAlwaysNotice is not null)
        {
            MicReadinessAlwaysNotice.Visibility = _warmMicrophonePolicyIndex == 4
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void SetOtherAudioBehaviorSelection(int index, bool triggerSave)
    {
        var behavior = SettingsPresenter.OtherAudioBehaviorFromIndex(index);
        _otherAudioBehaviorIndex = SettingsPresenter.OtherAudioBehaviorIndex(behavior);
        UpdateOtherAudioSegmentButtons(behavior);

        if (triggerSave && !_isApplyingSettings && _settings is not null)
        {
            _ = TriggerAutoSaveAsync();
        }
    }

    private void UpdateOtherAudioSegmentButtons(OtherAudioBehavior behavior)
    {
        if (OtherAudioContinueSegmentButton is null)
        {
            return;
        }

        ApplySegmentButtonState(OtherAudioContinueSegmentButton, behavior == OtherAudioBehavior.Off);
        ApplySegmentButtonState(OtherAudioLowerSegmentButton, behavior == OtherAudioBehavior.TurnDown);
        ApplySegmentButtonState(OtherAudioMuteSegmentButton, behavior == OtherAudioBehavior.Mute);
        ApplySegmentButtonState(OtherAudioPauseSegmentButton, behavior == OtherAudioBehavior.Pause);
        if (OtherAudioFootnoteText is not null)
        {
            OtherAudioFootnoteText.Text = OtherAudioCopy.Footnote(behavior);
        }
    }

    internal void TopPositionSegmentButton_Click(object sender, RoutedEventArgs e) =>
        SetOverlayPositionSelection(0, triggerSave: true);

    internal void BottomPositionSegmentButton_Click(object sender, RoutedEventArgs e) =>
        SetOverlayPositionSelection(1, triggerSave: true);

    private void SetOverlayPositionSelection(int index, bool triggerSave)
    {
        var normalized = index == 1 ? 1 : 0;
        _selectedOverlayPositionIndex = normalized;
        UpdateOverlayPositionSegmentButtons();

        if (triggerSave && !_isApplyingSettings && _settings is not null)
        {
            _ = PersistAppearanceChoicesAsync();
        }
    }

    private void UpdateOverlayPositionSegmentButtons()
    {
        ApplySegmentButtonState(TopPositionSegmentButton, _selectedOverlayPositionIndex == 0);
        ApplySegmentButtonState(BottomPositionSegmentButton, _selectedOverlayPositionIndex == 1);
    }

    /// <summary>Applies and persists a single-selection Recording Pill card choice immediately.</summary>
    internal async void PillStyleCardChecked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }

        var livePreviewEnabled = ReferenceEquals(sender, ReadingWellPillButton);
        if (ReferenceEquals(sender, LevelRailPillButton))
        {
            _lastWithoutWordsPillDesign = RecordingPillDesign.LevelRail;
        }
        else if (ReferenceEquals(sender, CapsulePillButton))
        {
            _lastWithoutWordsPillDesign = RecordingPillDesign.Classic;
        }

        _isApplyingSettings = true;
        try
        {
            if (LivePreviewToggle is not null)
            {
                LivePreviewToggle.IsOn = livePreviewEnabled;
                RefreshLivePreviewSectionPresentation();
            }
            UpdateRecordingPillBlockerBanner(livePreviewEnabledOverride: livePreviewEnabled);
        }
        finally
        {
            _isApplyingSettings = false;
        }

        await PersistRecordingPillSelectionAsync(livePreviewEnabled, _lastWithoutWordsPillDesign)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Writes the Appearance choices, and nothing else.
    /// </summary>
    /// <remarks>
    /// ONLY THESE FIELDS, DELIBERATELY. The Save button builds a whole settings object out of
    /// every control in the window, which is right for a button the user pressed and wrong for a
    /// side effect of clicking a theme or position segment: it would commit half-finished edits
    /// sitting on other pages that the user has not chosen to save yet.
    /// </remarks>
    private async Task PersistAppearanceChoicesAsync()
    {
        // THE CONTROLS ARE READ HERE, ON THE UI THREAD, AND APPLIED INSIDE THE GATE by the
        // presenter - so a click that overlaps another writer builds on what is actually stored,
        // and no control is read from the thread the wait ends on.
        var choices = new AppearanceChoices(
            ThemeFromIndex(_selectedThemeIndex),
            OverlayPositionFromIndex(_selectedOverlayPositionIndex),
            PillDesignWithoutWordsFromControls());
        var result = await _session.Settings.SaveAppearanceAsync(choices).ConfigureAwait(true);
        HandleAppearanceSaveResult(result);
    }

    private async Task PersistRecordingPillSelectionAsync(
        bool livePreviewEnabled,
        RecordingPillDesign withoutWordsDesign)
    {
        var result = await _session.Settings
            .SaveRecordingPillSelectionAsync(livePreviewEnabled, withoutWordsDesign)
            .ConfigureAwait(true);
        HandleAppearanceSaveResult(result);
    }

    private void HandleAppearanceSaveResult(SettingsSaveResult result)
    {
        if (result.Saved)
        {
            PublishSettings();
        }
        else if (result.Refusal != SettingsSaveRefusal.Closing && !ExplainedNotSaved(result.Refusal))
        {
            ShowMessage(
                Loc.T("That choice was not kept"),
                Loc.T("It is applied for now, but the app will start with your previous appearance until "
                    + "settings can be written again."),
                InfoBarSeverity.Warning);
        }
    }

    /// <summary>
    /// Keeps every button that acts on a list selection in step with that selection.
    /// </summary>
    /// <remarks>
    /// These buttons were live with nothing selected. Clicking one was not destructive - each
    /// handler guards and shows "Select a dictation first" - but offering an action and then
    /// telling the user off for taking it is the difference between working and finished. The
    /// button should not be there to click.
    ///
    /// "Delete all history" tracks the LIST rather than the selection: with no history there is
    /// nothing to delete, and a live button promising otherwise is the same defect one step over.
    /// </remarks>
    private void UpdateSelectionDependentButtons()
    {
        if (_shuttingDownProductWindows || _session.Closing)
        {
            return;
        }

        UpdateHistorySelectionDependentButtons();

        if (IsDictionaryPageLoaded)
        {
            _dictionaryPageView?.UpdateSelectionUi(CurrentCustomWords.Count);
        }

        if (IsSnippetsPageLoaded && ExportSnippetsButton is not null)
        {
            ExportSnippetsButton.IsEnabled = (_settings?.UserData.Snippets.Count ?? 0) > 0;
        }
    }

    /// <summary>Says why a settings write did not happen, in the words for that cause.</summary>
    /// <remarks>
    /// THE CAUSE IS THE PRESENTER'S TO NAME AND THIS WINDOW'S TO SAY. Closing says nothing: a click
    /// that lands as the window is going away is refused on purpose, and telling somebody their
    /// settings storage broke as they quit is both alarming and untrue.
    /// </remarks>
    internal void ShowSettingsRefusal(SettingsSaveRefusal refusal)
    {
        if (refusal == SettingsSaveRefusal.Closing)
        {
            return;
        }

        // A start that could not read the saved files says why the first time a change is refused (#647).
        if (!ExplainedNotSaved(refusal))
        {
            switch (refusal)
            {
                case SettingsSaveRefusal.InvalidValues:
                    ShowMessage(
                        Loc.T("Settings were not saved"),
                        Loc.T("One or more values are invalid. Your previous settings remain active."),
                        InfoBarSeverity.Error);
                    break;
                case SettingsSaveRefusal.StorageBlocked:
                    ShowMessage(Loc.T("Windows blocked settings storage"), Loc.T("Your previous settings remain active."), InfoBarSeverity.Error);
                    break;
                default:
                    ShowMessage(Loc.T("Settings storage is unavailable"), Loc.T("Your previous settings remain active."), InfoBarSeverity.Error);
                    break;
            }
        }

        // Setup covers the window's message bar, so it says the same in its own (#783). A start that cannot
        // read the saved files already says why there.
        if (OnboardingView is { Visibility: Visibility.Visible } && _whyNotSaved is null)
        {
            if (_pendingOnboardingReliabilityNotice != _setupRefusalNotice)
            {
                _noticeUnderRefusal = _pendingOnboardingReliabilityNotice;
            }

            SetOnboardingReliabilityNotice(OperationInfoBar.Title, OperationInfoBar.Message);
            _setupRefusalNotice = _pendingOnboardingReliabilityNotice;
        }

        // Only where Windows refused the write. A value refused for its own reason stays, to be corrected.
        if (refusal is SettingsSaveRefusal.StorageBlocked or SettingsSaveRefusal.StorageUnavailable)
        {
            PutControlsBackToSaved();
        }
    }

    private (string Title, string Message)? _setupRefusalNotice;
    private (string Title, string Message)? _noticeUnderRefusal;
    private int _controlsPutBack;

    /// <summary>Takes the refusal off setup's bar before the next try, which says it again if it must.</summary>
    private void ForgetSetupRefusal()
    {
        // Only its own: a notice that replaced it says something else. One it covered comes back.
        if (_setupRefusalNotice is { } mine && _pendingOnboardingReliabilityNotice == mine)
        {
            if (_noticeUnderRefusal is { } under)
            {
                SetOnboardingReliabilityNotice(under.Title, under.Message);
            }
            else
            {
                ClearOnboardingReliabilityNotice();
            }
        }

        _setupRefusalNotice = _noticeUnderRefusal = null;
    }

    /// <summary>After Windows refused a save, every control shows what is really saved again (#783).</summary>
    /// <remarks>
    /// NOTHING HERE SAVES: the controls are filled under the applying guard, and the model list is told to
    /// pick nothing. Theme and pill keep the choice, as their own message says. A key, or an address
    /// being typed, stays.
    /// </remarks>
    private void PutControlsBackToSaved()
    {
        _controlsPutBack++;
        _settings = _session.Settings.Current;
        var typedKey = ApiKeyPasswordBox?.Password;
        var typedAddress = OllamaEndpointTextBox is { FocusState: not FocusState.Unfocused } address ? address.Text : null;
        ApplySettingsToControls(afterRefusal: true);
        if (ApiKeyPasswordBox is not null && typedKey is not null)
        {
            ApiKeyPasswordBox.Password = typedKey;
        }

        if (OllamaEndpointTextBox is not null && typedAddress is not null)
        {
            OllamaEndpointTextBox.Text = typedAddress;
        }

        if (MicrophoneComboBox is not null)
        {
            _ = LoadMicrophonesAsync();
        }

        RefreshMeetingsPage();
        NotifyFileImportUsageMetricsToggle(
            (_settings.Observability ?? ObservabilityPreferences.Default).ShareAnonymousTelemetry);
    }

    /// <summary>Takes the presenter's settings as this window's, and tells the app.</summary>
    private void PublishSettings()
    {
        _settings = _session.Settings.Current;
        _overlayWindow.ApplyPreferences(
            _settings.Preferences.OverlayPosition,
            _settings.Preferences.LivePreviewEnabled,
            _settings.Preferences.PillDesignWithoutWords,
            _settings.Preferences.PillDesignWithWords);
        SettingsChanged?.Invoke(_settings);
        // AI polish decides whether "Use what's on screen" can be used.
        UpdateClipboardPasteRowsAvailability();
        // A changed microphone pick does not re-read the device list, so the line is redrawn here.
        RefreshMicrophonePassedOverNote();
        RefreshFastBluetoothRows();
        SyncAppliedWhisperLanguageStatus(
            _settings.Preferences.Dictation.WhisperLanguage,
            _settings.Preferences.Dictation.EnglishSpelling);
        if (IsSettingsPageLoaded)
        {
            UpdateRecordTranslateAvailabilityUi();
        }
    }

    [Flags]
    private enum UserDataRefreshScope
    {
        None = 0,
        Dictionary = 1,
        VocabularyPacks = 2,
        Snippets = 4,
        All = Dictionary | VocabularyPacks | Snippets,
    }

    private void RefreshReusableUserDataViews() =>
        ApplyUserDataRefresh(UserDataRefreshScope.All);

    private void ApplyUserDataRefresh(UserDataRefreshScope scope)
    {
        if (scope.HasFlag(UserDataRefreshScope.Dictionary) && IsDictionaryPageLoaded)
        {
            _dictionaryPageView?.ApplyWords(
                CurrentCustomWords,
                isPageVisible: DictionaryPage is { Visibility: Visibility.Visible });
        }

        if (scope.HasFlag(UserDataRefreshScope.VocabularyPacks) && IsDictionaryPageLoaded)
        {
            RefreshVocabularyPacksPanel();
        }

        if (scope.HasFlag(UserDataRefreshScope.Snippets))
        {
            if (IsSnippetsPageLoaded)
            {
                RefreshSnippetKeywordViews(force: false);
            }

            _snippetsViewDirty = true;
            if (IsSnippetsPageLoaded && SnippetsPage is { Visibility: Visibility.Visible })
            {
                ScheduleSnippetRefresh(debounce: false);
            }
            else if (IsSnippetsPageLoaded)
            {
                var snippets = _settings?.UserData.Snippets ?? (IReadOnlyList<SnippetEntry>)Array.Empty<SnippetEntry>();
                if (SnippetCountText is not null)
                {
                    SnippetCountText.Text = snippets.Count == 0
                        ? string.Empty
                        : SnippetImportCopy.CountLabel(snippets.Count, snippets.Count, searching: false);
                }

                UpdateSelectionDependentButtons();
            }
        }
    }

    public void SyncExternalSettingsUpdate()
    {
        var microphoneBefore = _settings.PreferredMicrophoneId;
        _settings = _session.Settings.Current;
        if (!string.Equals(microphoneBefore, _settings.PreferredMicrophoneId, StringComparison.Ordinal))
        {
            _ = LoadMicrophonesAsync();
        }

        RefreshMicrophonePassedOverNote();
        RefreshFastBluetoothRows();
        ApplyUserDataRefresh(UserDataRefreshScope.Dictionary | UserDataRefreshScope.VocabularyPacks);
        RefreshLearnMemoryUi();
    }

    /// <summary>A quiet write: applied through the presenter, published on success, silent on refusal.</summary>
    /// <remarks>
    /// THE TRANSACTION IS THE PRESENTER'S. One at a time, each change derived from what is actually
    /// stored, a transform rather than a record - all of that is SettingsPresenter and its tests.
    /// This is the window's side: the settings it holds and the app it tells.
    /// </remarks>
    /// <param name="say">A person asked for this change, so a refusal is said.</param>
    private async Task<bool> UpdateSettingsAsync(Func<AppSettings, AppSettings> change, bool say = false)
    {
        var result = await _session.Settings.SaveAsync(change).ConfigureAwait(true);
        if (!result.Saved)
        {
            if (say && result.Refusal is { } refusal)
            {
                ShowSettingsRefusal(refusal);
            }

            return false;
        }

        PublishSettings();
        return true;
    }

    private async Task SaveMicrophoneChoiceAsync(string? deviceId)
    {
        var result = await _session.Settings
            .SaveAsync(current => current with { PreferredMicrophoneId = deviceId })
            .ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            return;
        }

        PublishSettings();
    }

    private Task SaveShowBluetoothTipsAsync() =>
        SaveDirectPreferenceToggleAsync(
            ShowBluetoothTipsToggle,
            prefs => prefs.ShowBluetoothTips,
            (prefs, value) => prefs with { ShowBluetoothTips = value });

    private Task SaveInstallUpdatesAutomaticallyAsync() => _installOrigin.UpdatesFromWebsite()
        ? SaveInstallWebsiteUpdatesAutomaticallyAsync()
        : SaveDirectPreferenceToggleAsync(
            InstallUpdatesAutomaticallyToggle,
            prefs => prefs.InstallUpdatesAutomatically,
            (prefs, value) => prefs with { InstallUpdatesAutomatically = value });

    private async Task SaveInstallWebsiteUpdatesAutomaticallyAsync()
    {
        if (_isApplyingSettings || InstallUpdatesAutomaticallyToggle is not { } toggle)
        {
            return;
        }

        var on = toggle.IsOn;
        // Turning it on tries a version that was given up on again.
        var saved = await UpdateSettingsAsync(
            current => current with
            {
                InstallWebsiteUpdatesAutomatically = on,
                GivenUpUpdateVersion = on ? null : current.GivenUpUpdateVersion,
            },
            say: true).ConfigureAwait(true);
        if (!saved)
        {
            WithApplyingSettings(() => toggle.IsOn = _settings.InstallWebsiteUpdatesAutomatically);
        }
    }

    private async Task SaveDirectPreferenceToggleAsync(
        ToggleSwitch? toggle,
        Func<UserPreferences, bool> readCurrent,
        Func<UserPreferences, bool, UserPreferences> applyValue)
    {
        if (_isApplyingSettings || toggle is null)
        {
            return;
        }

        var desiredValue = toggle.IsOn;
        var result = await _session.Settings.SaveAsync(current => current with
        {
            Preferences = applyValue(current.Preferences, desiredValue),
        }).ConfigureAwait(true);

        if (!result.Saved)
        {
            _isApplyingSettings = true;
            try
            {
                toggle.IsOn = readCurrent(_settings.Preferences);
            }
            finally
            {
                _isApplyingSettings = false;
            }

            if (result.Refusal is { } refusal)
            {
                ShowSettingsRefusal(refusal);
            }

            return;
        }

        PublishSettings();
    }

    /// <summary>A write the user asked for: applied through the presenter, and answered either way.</summary>
    private async Task<bool> TrySaveAsync(
        Func<AppSettings, AppSettings> change,
        string title,
        string message)
    {
        var result = await _session.Settings.SaveAsync(change).ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            return false;
        }

        PublishSettings();
        ApplySettingsToControls();
        ShowMessage(title, message, InfoBarSeverity.Success);
        return true;
    }

    /// <param name="afterRefusal">Theme, pill and lists of words stay as they are: a refused save changed none of them.</param>
    private void ApplySettingsToControls(bool afterRefusal = false)
    {
        RefreshRecordingNotice();
        _isApplyingSettings = true;
        try
        {
            var preferences = _settings.Preferences;
            EnviousWispr.Audio.AudioInputChannelRegistry.Configure(preferences.InputChannelByDeviceId);
            _otherAudioBehaviorIndex = SettingsPresenter.OtherAudioBehaviorIndex(preferences.OtherAudioBehavior);
            _warmMicrophonePolicyIndex = SettingsPresenter.WarmMicrophonePolicyIndex(preferences.Dictation.WarmMicrophonePolicy);
            _lastActiveEngine = preferences.Dictation.FinalEngine;
            _selectedWhisperLanguage = LanguageCatalog.NormalizeOrDefault(preferences.Dictation.WhisperLanguage);
            _spokenPunctuationStartWords = CloneStartWordOverrides(preferences.Dictation.SpokenPunctuationStartWords);
            _englishPeriodWordEnabled = preferences.Dictation.EnglishPeriodWordEnabled;
            _openAiFasterPolish = preferences.Polish.OpenAiFasterPolish;
            _anthropicFasterPolish = preferences.Polish.AnthropicFasterPolish;
            _recordingModeIndex = (int)preferences.Dictation.RecordingMode;
            _selectedRecordingSoundPairing = preferences.RecordingSoundPairing;
            if (!afterRefusal)
            {
                _selectedThemeIndex = ThemeIndex(preferences.Theme);
                _selectedOverlayPositionIndex = OverlayPositionIndex(preferences.OverlayPosition);
                _lastWithoutWordsPillDesign = preferences.PillDesignWithoutWords == RecordingPillDesign.LevelRail
                    ? RecordingPillDesign.LevelRail
                    : RecordingPillDesign.Classic;
            }

            if (preferences.Polish.Provider != PolishProvider.None)
            {
                _lastNonNonePolishProvider = preferences.Polish.Provider;
            }

            var persistedEgOneId = preferences.Polish.EgOneModelId;
            if (!EnginePolishPresentation.IsKnownEgOneModelId(persistedEgOneId) &&
                preferences.Polish.Provider == PolishProvider.EgOne)
            {
                persistedEgOneId = preferences.Polish.ModelId;
            }

            _selectedEgOneModelId = EnginePolishPresentation.NormalizeOptionalEgOneModelId(persistedEgOneId);
            _openAiAuthMode = preferences.Polish.OpenAiAuthMode;
            _chatGptPlanNoticeAcknowledged = _settings.ChatGptPlanNoticeAcknowledged;
            _selectedPolishModelId = _polishModelSetByApp = preferences.Polish.Provider == PolishProvider.EgOne
                ? EnginePolishPresentation.NormalizeEgOneModelId(_selectedEgOneModelId)
                : preferences.Polish.ModelId ?? string.Empty;
            _lastActivePolishProvider = preferences.Polish.Provider;
            SelectChoice(PolishProviderChoices, PolishProviderIndex(preferences.Polish.Provider));
            UpdateOpenAiAuthModeUi();

            if (!afterRefusal)
            {
                ApplyTheme(preferences.Theme);
                _overlayWindow.ApplyPreferences(
                    preferences.OverlayPosition,
                    preferences.LivePreviewEnabled,
                    preferences.PillDesignWithoutWords,
                    preferences.PillDesignWithWords);
            }

            if (IsDictionaryPageLoaded)
            {
                ApplySettingsToDictionaryPageControlsCore();
            }

            if (IsSettingsPageLoaded)
            {
                ApplySettingsToSettingsPageControlsCore(includeAppearance: !afterRefusal);
            }

            if (!afterRefusal)
            {
                RefreshReusableUserDataViews();
            }

            UpdateHistoryPolishState();
        }
        finally
        {
            _isApplyingSettings = false;
        }

        if (IsSettingsPageLoaded)
        {
            if (ApiKeyPasswordBox is not null)
            {
                ApiKeyPasswordBox.Password = string.Empty;
            }

            RefreshApiKeyStatus();
            // A model the list picked for itself is not saved: it would show unsaved, or be saved and refused again.
            _ = RefreshPolishModelChoicesAsync(
                _settings.Preferences.Polish.Provider,
                chooseDefault: false,
                pickModels: !afterRefusal);
        }
    }

    private void ApplySettingsToDictionaryPageControls()
    {
        var previous = _isApplyingSettings;
        _isApplyingSettings = true;
        try
        {
            ApplySettingsToDictionaryPageControlsCore();
        }
        finally
        {
            _isApplyingSettings = previous;
        }
    }

    private void ApplySettingsToDictionaryPageControlsCore()
    {
        var dictation = _settings.Preferences.Dictation;
        if (DictionaryEnabledToggle is not null)
        {
            DictionaryEnabledToggle.IsOn = dictation.WordCorrectionEnabled;
        }

        if (LearnFromEditsToggle is not null)
        {
            LearnFromEditsToggle.IsOn = dictation.LearnFromEditsEnabled;
        }

        if (FixLearnedWordsToggle is not null)
        {
            FixLearnedWordsToggle.IsOn = dictation.FixLearnedWordsEnabled;
        }

        UpdateQuickAddShortcutBadge();
        RefreshLearnMemoryUi();
    }

    private void ApplySettingsToSettingsPageControls()
    {
        var previous = _isApplyingSettings;
        _isApplyingSettings = true;
        try
        {
            ApplySettingsToSettingsPageControlsCore();
        }
        finally
        {
            _isApplyingSettings = previous;
        }
    }

    private void ApplySettingsToSettingsPageControlsCore(bool includeAppearance = true)
    {
        if (_settingsPageView?.EngineSectionView is not null) ApplySettingsToEngineSectionCore();
        if (_settingsPageView?.KeybindsSectionView is not null) ApplySettingsToKeybindsSectionCore();
        if (_settingsPageView?.MicrophoneSectionView is not null) ApplySettingsToMicrophoneSectionCore();
        if (_settingsPageView?.AiPolishSectionView is not null) ApplySettingsToAiPolishSectionCore();
        if (_settingsPageView?.AppRecordingsSectionView is not null) ApplySettingsToAppRecordingsSectionCore();
        if (includeAppearance && _settingsPageView?.AppAppearanceSectionView is not null) ApplySettingsToAppAppearanceSectionCore();
        if (_settingsPageView?.LivePreviewSectionView is not null) ApplySettingsToLivePreviewSectionCore();
        if (includeAppearance && _settingsPageView?.PillSectionView is not null) ApplySettingsToPillSectionCore();
        if (_settingsPageView?.ChimesSectionView is not null) ApplySettingsToChimesSectionCore();
        if (_settingsPageView?.ClipboardSectionView is not null) ApplySettingsToClipboardSectionCore();
        if (_settingsPageView?.AppUpdatesLicensesSectionView is not null) ApplySettingsToAppUpdatesLicensesSectionCore();
        if (_settingsPageView?.AppPrivacySectionView is not null) ApplySettingsToAppPrivacySectionCore();
        if (_settingsPageView?.DiagnosticsSectionView is not null) ApplySettingsToDiagnosticsSectionCore();
    }

    private void ApplySettingsToEngineSectionCore()
    {
        var dictation = _settings.Preferences.Dictation;
        RenderSpeechEngineCards(dictation.FinalEngine);
        if (EnglishSpellingComboBox is not null)
        {
            EnglishSpellingComboBox.SelectedIndex = (int)dictation.EnglishSpelling;
        }
        UpdateActiveEngineDisplay(dictation.FinalEngine);
        SyncAppliedWhisperLanguageStatus(dictation.WhisperLanguage, dictation.EnglishSpelling);
        if (FillerRemovalToggle is not null) FillerRemovalToggle.IsOn = dictation.FillerRemovalEnabled;
        if (EmojiFormatterToggle is not null) EmojiFormatterToggle.IsOn = dictation.EmojiFormatterEnabled;
        if (SpokenPunctuationToggle is not null) SpokenPunctuationToggle.IsOn = dictation.SpokenPunctuationEnabled;
        if (CasualModeToggle is not null) CasualModeToggle.IsOn = dictation.CasualModeEnabled;
        if (AutoStopToggle is not null) AutoStopToggle.IsOn = dictation.AutoStopEnabled;
        if (AutoStopSecondsBox is not null) AutoStopSecondsBox.Value = dictation.AutoStopSilenceSeconds;
        UpdateAutoStopAvailability();
    }

    private void ApplySettingsToKeybindsSectionCore()
    {
        var dictation = _settings.Preferences.Dictation;
        if (ChangeHotkeyButton is not null) ChangeHotkeyButton.Shortcut = dictation.PushToTalkGesture;
        if (ChangeRecordUnpolishedHotkeyButton is not null) ChangeRecordUnpolishedHotkeyButton.Shortcut = dictation.RecordUnpolishedGesture;
        if (ChangeRecordTranslateHotkeyButton is not null) ChangeRecordTranslateHotkeyButton.Shortcut = dictation.RecordTranslateGesture;
        if (RecordTranslateLanguageComboBox is not null)
        {
            RecordTranslateLanguageComboBox.ItemsSource ??=
                EnviousWispr.Core.Dictation.TranslationTargetCatalog.All;
            RecordTranslateLanguageComboBox.SelectedIndex =
                EnviousWispr.Core.Dictation.TranslationTargetCatalog.IndexOf(
                    dictation.TranslationTargetLanguage);
        }

        UpdateRecordTranslateAvailabilityUi();
        SetRecordingMode((int)dictation.RecordingMode, triggerSave: false);
        if (ChangeCancelHotkeyButton is not null) ChangeCancelHotkeyButton.Shortcut = dictation.CancelGesture;
        if (EscapeRecoveryToggle is not null) EscapeRecoveryToggle.IsOn = dictation.EscapeRecoveryEnabled;
        if (ChangeQuickAddHotkeyButton is not null) ChangeQuickAddHotkeyButton.Shortcut = dictation.QuickAddGesture;
        if (ChangePasteLastHotkeyButton is not null) ChangePasteLastHotkeyButton.Shortcut = dictation.PasteLastGesture;
        if (ChangeCopyLastHotkeyButton is not null) ChangeCopyLastHotkeyButton.Shortcut = dictation.CopyLastGesture;
        RefreshKeybindConflicts();
    }

    private void ApplySettingsToMicrophoneSectionCore()
    {
        var preferences = _settings.Preferences;
        SetWarmMicrophonePolicySelection(
            SettingsPresenter.WarmMicrophonePolicyIndex(preferences.Dictation.WarmMicrophonePolicy),
            triggerSave: false);
        SetOtherAudioBehaviorSelection(
            SettingsPresenter.OtherAudioBehaviorIndex(preferences.OtherAudioBehavior),
            triggerSave: false);
        RefreshMicrophoneInputChannelUi();
        if (SilentMicWarningsToggle is not null) SilentMicWarningsToggle.IsOn = preferences.Dictation.SilentMicWarningsEnabled;
        if (ShowBluetoothTipsToggle is not null) ShowBluetoothTipsToggle.IsOn = preferences.ShowBluetoothTips;
        RefreshFastBluetoothRows();
    }

    private void ApplySettingsToAiPolishSectionCore()
    {
        var polish = _settings.Preferences.Polish;
        if (EgOneUnloadPolicyComboBox is not null)
        {
            EgOneUnloadPolicyComboBox.SelectedIndex = SettingsPresenter.PolishUnloadPolicyIndex(polish.UnloadPolicy);
        }
        UpdateEgOneUnloadImmediatelyNotice();
        var s1Control = polish.S1Control ?? EnviousWispr.Core.Polish.S1ControlSettings.Default;
        if (S1MiniToneComboBox is not null) S1MiniToneComboBox.SelectedIndex = (int)s1Control.Styling;
        if (S1MiniStructureComboBox is not null) S1MiniStructureComboBox.SelectedIndex = (int)s1Control.Structure;
        if (S1MiniContextComboBox is not null) S1MiniContextComboBox.SelectedIndex = (int)s1Control.Context;
        UpdateActivePolishProviderDisplay();
        UpdateFasterPolishUi();
        if (OllamaEndpointTextBox is not null) OllamaEndpointTextBox.Text = polish.OllamaEndpoint ?? string.Empty;
        UpdateEgOneCards();
    }

    private void ApplySettingsToAppRecordingsSectionCore()
    {
        var history = _settings.Preferences.History;
        if (HistoryEnabledToggle is not null) HistoryEnabledToggle.IsOn = history.IsEnabled;
        if (RetentionDaysComboBox is not null) ApplyHistoryRetentionChoice(history.RetentionDays);
    }

    private void ApplySettingsToAppAppearanceSectionCore() =>
        SetThemeSelection(ThemeIndex(_settings.Preferences.Theme), triggerSave: false);

    private void ApplySettingsToLivePreviewSectionCore()
    {
        var preferences = _settings.Preferences;
        if (LivePreviewToggle is not null) LivePreviewToggle.IsOn = preferences.LivePreviewEnabled;
        if (LivePreviewParakeetEngineCard is not null) LivePreviewParakeetEngineCard.IsChecked = preferences.LivePreviewEngine == LivePreviewEngineChoice.Parakeet;
        if (LivePreviewWhisperEngineCard is not null) LivePreviewWhisperEngineCard.IsChecked = preferences.LivePreviewEngine == LivePreviewEngineChoice.Whisper;
        RefreshLivePreviewSectionPresentation();
    }

    private void ApplySettingsToPillSectionCore()
    {
        SetOverlayPositionSelection(OverlayPositionIndex(_settings.Preferences.OverlayPosition), triggerSave: false);
        UpdatePillDesignControls();
    }

    private void ApplySettingsToChimesSectionCore()
    {
        var preferences = _settings.Preferences;
        if (PlayRecordingSoundsToggle is not null) PlayRecordingSoundsToggle.IsOn = preferences.PlayRecordingSounds;
        SelectChimePairing(preferences.RecordingSoundPairing, triggerSave: false);
        UpdateChimeCardsVisuals();
    }

    private void ApplySettingsToClipboardSectionCore()
    {
        var preferences = _settings.Preferences;
        if (CopyInsteadOfPasteToggle is not null) CopyInsteadOfPasteToggle.IsOn = preferences.CopyInsteadOfPaste;
        if (ReturnToStartWindowToggle is not null) ReturnToStartWindowToggle.IsOn = preferences.PasteTargetMode == PasteTargetMode.WhereDictationStarted;
        if (SmartInsertionToggle is not null) SmartInsertionToggle.IsOn = preferences.SmartInsertionEnabled;
        if (ScreenAwarenessToggle is not null) ScreenAwarenessToggle.IsOn = preferences.ScreenAwarenessEnabled;
        ShowScreenSkippedApps(preferences.ScreenSkippedApps ?? []);
        if (ExcludeFromClipboardHistoryToggle is not null) ExcludeFromClipboardHistoryToggle.IsOn = preferences.ExcludeDictationsFromClipboardHistory;
        if (RemoteDesktopPasteModeComboBox is not null)
        {
            RemoteDesktopPasteModeComboBox.SelectedIndex = SettingsPresenter.RemoteDesktopPasteModeIndex(
                preferences.RemoteDesktopPasteMode);
        }
        UpdateClipboardPasteRowsAvailability();
    }

    private void ApplySettingsToAppUpdatesLicensesSectionCore()
    {
        var preferences = _settings.Preferences;
        if (InstallUpdatesAutomaticallyToggle is not null)
        {
            InstallUpdatesAutomaticallyToggle.IsOn = _installOrigin.UpdatesFromWebsite()
                ? _settings.InstallWebsiteUpdatesAutomatically
                : preferences.InstallUpdatesAutomatically;
        }
        if (ShowTrayUpdateAlertToggle is not null) ShowTrayUpdateAlertToggle.IsOn = preferences.ShowTrayUpdateAlert;
    }

    private void ApplySettingsToAppPrivacySectionCore()
    {
        var observability = _settings.Observability ?? ObservabilityPreferences.Default;
        if (ShareUsageMetricsToggle is not null) ShareUsageMetricsToggle.IsOn = observability.ShareAnonymousTelemetry;
        if (SendCrashReportsToggle is not null) SendCrashReportsToggle.IsOn = observability.SendCrashReports;
        UpdateDiagnosticsStatusText(observability.SendCrashReports);
    }

    private void ApplySettingsToDiagnosticsSectionCore()
    {
        var observability = _settings.Observability ?? ObservabilityPreferences.Default;
        if (LocalDiagnosticsToggle is not null) LocalDiagnosticsToggle.IsOn = observability.LocalDiagnosticsEnabled;
        if (DiagnosticRetentionDaysBox is not null) DiagnosticRetentionDaysBox.Value = observability.DiagnosticRetentionDays;
    }

    private EnviousWispr.Core.Dictation.TranslationAvailability EvaluateRecordTranslateAvailabilityForUi()
    {
        var polish = _settings?.Preferences.Polish;
        bool? ollamaIsRemote = null;
        if (polish is { Provider: PolishProvider.Ollama } &&
            !string.IsNullOrWhiteSpace(polish.ModelId) &&
            _ollamaRows.Count > 0)
        {
            foreach (var row in _ollamaRows)
            {
                if (EnviousWispr.Core.Polish.OllamaModelCatalog.SameModel(row.Id, polish.ModelId))
                {
                    ollamaIsRemote = row.IsRemote;
                    break;
                }
            }
        }

        return EnviousWispr.Core.Dictation.TranslationAvailability.Evaluate(polish, ollamaIsRemote);
    }

    private void UpdateRecordTranslateAvailabilityUi()
    {
        if (!IsSettingsPageLoaded ||
            ChangeRecordTranslateHotkeyButton is null ||
            RecordTranslateLanguageComboBox is null ||
            RecordTranslateUnavailablePanel is null ||
            RecordTranslateUnavailableText is null)
        {
            return;
        }

        var availability = EvaluateRecordTranslateAvailabilityForUi();
        var available = availability.IsAvailable;
        var hasSavedBinding = !string.IsNullOrWhiteSpace(ChangeRecordTranslateHotkeyButton.Shortcut);
        var canClearUnavailableBinding = !available && hasSavedBinding;

        ChangeRecordTranslateHotkeyButton.IsEnabled = available || canClearUnavailableBinding;
        ChangeRecordTranslateHotkeyButton.OffersClear = canClearUnavailableBinding;

        RecordTranslateLanguageComboBox.IsEnabled = available;

        RecordTranslateLanguageComboBox.Opacity = available ? 1.0 : 0.6;

        RecordTranslateUnavailablePanel.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        RecordTranslateUnavailableText.Text =
            availability.UnavailableReason ??
            EnviousWispr.Core.Dictation.TranslationAvailability.UnavailableReasonCopy;
    }

    /// <summary>Commits a setting when the row beside its switch is tapped.</summary>
    /// <remarks>
    /// macOS COMMITS ON THE WHOLE ROW AND WINDOWS COMMITTED ONLY ON THE SWITCH, leaving two thirds
    /// of every settings row dead. Measured by clicking both ends of one on the running app: the
    /// left turned it on, the right did nothing.
    ///
    /// A TRANSPARENT ROW RATHER THAN A REBUILT CONTROL. Stretching the ToggleSwitch was tried and
    /// reverted - it widened the rectangle the accessibility tree reports without widening the area
    /// a pointer can reach, because WinUI does not hit-test space whose background is null and the
    /// stock template does not bind the control's background to anything that does. A Grid WITH a
    /// background is hit-tested, and it needs no copy of a control used on ten pages.
    ///
    /// A TAP ON THE SWITCH ITSELF IS LEFT ALONE. It bubbles up to here after the switch has already
    /// acted, and flipping again would undo it - so a tap inside the switch's own width is ignored
    /// and the control keeps its own behaviour, including the drag its track supports.
    /// </remarks>
    internal void SettingRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not Panel row)
        {
            return;
        }

        var toggle = row.Children.OfType<ToggleSwitch>().FirstOrDefault();
        if (toggle is null || !toggle.IsEnabled)
        {
            return;
        }

        if (IsDescendantOf(e.OriginalSource as DependencyObject, toggle) ||
            IsDescendantOfButtonWithinRow(e.OriginalSource as DependencyObject, row))
        {
            return;
        }

        // THE SWITCH OWNS ITS SWITCH AND NOTHING MORE, AND THE SWITCH IS NOW ALL IT IS. Every one of
        // these toggles carries no Header: its label is a sibling TextBlock in the same row, so the
        // control's own rectangle covers the switch and nothing a person would aim at expecting the
        // label to work. An earlier version resolved the template part named SwitchAreaGrid to draw
        // this line, which read a name Microsoft does not publish as a contract and would have gone
        // quietly back to a dead label the first time a template changed.
        var where = e.GetPosition(toggle);
        if (where.X >= 0 && where.X <= toggle.ActualWidth &&
            where.Y >= 0 && where.Y <= toggle.ActualHeight)
        {
            return;
        }

        toggle.IsOn = !toggle.IsOn;
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDescendantOfButtonWithinRow(DependencyObject? source, DependencyObject row)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, row); current = VisualTreeHelper.GetParent(current))
        {
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyHistoryRetentionChoice(int retentionDays)
    {
        var choiceState = HistoryRetentionChoices.Resolve(retentionDays);
        RetentionDaysComboBox.ItemsSource = choiceState.Options;
        RetentionDaysComboBox.SelectedIndex = choiceState.SelectedIndex;
    }

    private double SelectedRetentionDays() =>
        HistoryRetentionChoices.SelectedDaysOrFallback(
            RetentionDaysComboBox.SelectedItem,
            _settings.Preferences.History.RetentionDays);

    /// <summary>Applies a theme to everything the app draws, not only this window.</summary>
    /// <remarks>
    /// EVERY TOP-LEVEL SURFACE, NOT JUST THIS ONE. The recording pill is its own window and the
    /// caption buttons are drawn by Windows; neither is inside this window's visual tree, so
    /// neither followed a theme set here. Both were wrong in the same way for the same reason, and
    /// the pill's was worse because this window shows a PREVIEW of it that did follow the theme -
    /// so the preview showed a pill that would never appear.
    ///
    /// The caption buttons are not called from here on purpose: they follow the RESOLVED theme,
    /// which also changes when Windows switches underneath an app left on "Use Windows setting".
    /// They listen for that instead. The pill takes the requested theme directly, because it
    /// inherits the same resolution rules once it has it.
    /// </remarks>
    public void ApplyThemeFromExternal(AppTheme theme)
    {
        var previousApplying = _isApplyingSettings;
        _isApplyingSettings = true;
        try
        {
            SetThemeSelection(ThemeIndex(theme), triggerSave: false);
        }
        finally
        {
            _isApplyingSettings = previousApplying;
        }
    }

    private void ApplyTheme(AppTheme theme)
    {
        var requested = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        WindowRoot.RequestedTheme = requested;
        ApplySunlitBackdrop();
        _overlayWindow?.ApplyTheme(requested);
    }

    // THE MAPS BETWEEN A CHOICE'S INDEX AND WHAT IT MEANS ARE THE PRESENTER'S (plan-2 step 11): the
    // Save reads them there, and the window asks the same ones when it fills its controls or applies
    // a theme the moment it is chosen, so the two directions cannot drift apart.
    private static AppTheme ThemeFromIndex(int index) => SettingsPresenter.ThemeFromIndex(index);

    private static int ThemeIndex(AppTheme theme) => SettingsPresenter.ThemeIndex(theme);

    private static OverlayPillPosition OverlayPositionFromIndex(int index) => SettingsPresenter.OverlayPositionFromIndex(index);

    private static int OverlayPositionIndex(OverlayPillPosition position) => SettingsPresenter.OverlayPositionIndex(position);

    internal void RecordingPillCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveThreeCardGridLayout(
            RecordingPillCardsGrid,
            e.NewSize.Width,
            stackThreshold: 620,
            [CapsulePillButton, LevelRailPillButton, ReadingWellPillButton]);

    private RecordingPillDesign PillDesignWithoutWordsFromControls()
    {
        if (LevelRailPillButton?.IsChecked == true)
        {
            return RecordingPillDesign.LevelRail;
        }

        if (CapsulePillButton?.IsChecked == true)
        {
            return RecordingPillDesign.Classic;
        }

        return _lastWithoutWordsPillDesign == RecordingPillDesign.LevelRail
            ? RecordingPillDesign.LevelRail
            : RecordingPillDesign.Classic;
    }

    private void UpdatePillDesignControls()
    {
        if (CapsulePillButton is null || LevelRailPillButton is null || ReadingWellPillButton is null)
        {
            return;
        }

        var livePreviewEnabled = LivePreviewToggle?.IsOn ?? (_settings?.Preferences.LivePreviewEnabled ?? false);
        var previous = _isApplyingSettings;
        _isApplyingSettings = true;
        try
        {
            CapsulePillButton.IsEnabled = true;
            LevelRailPillButton.IsEnabled = true;
            ReadingWellPillButton.IsEnabled = true;

            if (livePreviewEnabled)
            {
                ReadingWellPillButton.IsChecked = true;
                CapsulePillButton.IsChecked = false;
                LevelRailPillButton.IsChecked = false;
            }
            else if (_lastWithoutWordsPillDesign == RecordingPillDesign.LevelRail)
            {
                LevelRailPillButton.IsChecked = true;
                CapsulePillButton.IsChecked = false;
                ReadingWellPillButton.IsChecked = false;
            }
            else
            {
                CapsulePillButton.IsChecked = true;
                LevelRailPillButton.IsChecked = false;
                ReadingWellPillButton.IsChecked = false;
            }
        }
        finally
        {
            _isApplyingSettings = previous;
        }

        UpdateRecordingPillBlockerBanner(livePreviewEnabledOverride: livePreviewEnabled);
    }

    private void UpdateClipboardPasteRowsAvailability()
    {
        if (CopyInsteadOfPasteToggle is null)
        {
            return;
        }

        var pasteEnabled = !CopyInsteadOfPasteToggle.IsOn;
        if (ReturnToStartWindowToggle is not null)
        {
            ReturnToStartWindowToggle.IsEnabled = pasteEnabled;
        }

        if (SmartInsertionToggle is not null)
        {
            SmartInsertionToggle.IsEnabled = pasteEnabled;
        }

        UpdateScreenAwarenessRow(pasteEnabled);

        if (RemoteDesktopPasteModeComboBox is not null)
        {
            RemoteDesktopPasteModeComboBox.IsEnabled = pasteEnabled;
        }

        var descriptionVisibility = pasteEnabled ? Visibility.Visible : Visibility.Collapsed;
        var pausedVisibility = pasteEnabled ? Visibility.Collapsed : Visibility.Visible;
        if (ReturnToStartWindowDescriptionText is not null)
        {
            ReturnToStartWindowDescriptionText.Visibility = descriptionVisibility;
        }

        if (ReturnToStartWindowPausedText is not null)
        {
            ReturnToStartWindowPausedText.Visibility = pausedVisibility;
        }

        if (SmartInsertionDescriptionText is not null)
        {
            SmartInsertionDescriptionText.Visibility = descriptionVisibility;
        }

        if (SmartInsertionPausedText is not null)
        {
            SmartInsertionPausedText.Visibility = pausedVisibility;
        }

        if (RemoteDesktopDescriptionText is not null)
        {
            RemoteDesktopDescriptionText.Visibility = descriptionVisibility;
        }

        if (RemoteDesktopPausedText is not null)
        {
            RemoteDesktopPausedText.Visibility = pausedVisibility;
        }
    }

    private void UpdateRecordingPillBlockerBanner(
        LivePreviewSectionPresentation? presentation = null,
        bool? livePreviewEnabledOverride = null)
    {
        if (RecordingPillBlockerBanner is null || RecordingPillBlockerText is null)
        {
            return;
        }

        var livePreviewEnabled = livePreviewEnabledOverride
            ?? LivePreviewToggle?.IsOn
            ?? (_settings?.Preferences.LivePreviewEnabled ?? false);
        // Only Reading Well needs Live Preview, and choosing it turns Live Preview on.
        if (!livePreviewEnabled || ReadingWellPillButton?.IsChecked != true)
        {
            RecordingPillBlockerBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var currentPresentation = presentation;
        if (currentPresentation is null)
        {
            var selectedEngine = LivePreviewWhisperEngineCard is not null
                ? (LivePreviewWhisperEngineCard.IsChecked == true ? LivePreviewEngineChoice.Whisper : LivePreviewEngineChoice.Parakeet)
                : (_settings?.Preferences.LivePreviewEngine ?? LivePreviewEngineChoice.Parakeet);
            currentPresentation = LivePreviewSettingsPresentation.Present(
                livePreviewEnabled,
                selectedEngine,
                _livePreviewParakeetInstalled,
                _livePreviewWhisperInstalled,
                _livePreviewWhisperDeliveryStage,
                _livePreviewWhisperDownloadPercent,
                _livePreviewWhisperDeliveryDetail,
                _livePreviewCanRemoveWhisper,
                _livePreviewNoSpeechModel);
        }

        if (currentPresentation is not null &&
            currentPresentation.ReadinessKind is LivePreviewReadinessKind.ParakeetModelMissing
                or LivePreviewReadinessKind.NeedsDownload
                or LivePreviewReadinessKind.NeedsSpeechModel
                or LivePreviewReadinessKind.DownloadFailed)
        {
            RecordingPillBlockerText.Text = currentPresentation.StatusDetailText;
            RecordingPillBlockerBanner.Visibility = Visibility.Visible;
            return;
        }

        RecordingPillBlockerBanner.Visibility = Visibility.Collapsed;
    }
}
