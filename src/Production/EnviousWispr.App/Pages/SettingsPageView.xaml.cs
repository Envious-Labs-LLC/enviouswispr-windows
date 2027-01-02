using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand tab shell for <see cref="SettingsPage"/> hosting lazy section views.</summary>
public sealed partial class SettingsPageView : UserControl
{
    private long _visibilityCallbackToken;

    public SettingsPageView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        Visibility = SettingsPage.Visibility;
        _visibilityCallbackToken = SettingsPage.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (_, _) => Visibility = SettingsPage.Visibility);
    }

    internal MainWindow Host { get; }

    internal Settings.DictationEngineSectionView? EngineSectionView { get; private set; }
    internal Settings.DictationMicrophoneSectionView? MicrophoneSectionView { get; private set; }
    internal Settings.DictationLivePreviewSectionView? LivePreviewSectionView { get; private set; }
    internal Settings.DictationPillSectionView? PillSectionView { get; private set; }
    internal Settings.DictationChimesSectionView? ChimesSectionView { get; private set; }
    internal Settings.DictationClipboardSectionView? ClipboardSectionView { get; private set; }
    internal Settings.KeybindsSectionView? KeybindsSectionView { get; private set; }
    internal Settings.TranscribeFileSectionView? TranscribeFileSectionView { get; private set; }
    internal Settings.AiPolishSectionView? AiPolishSectionView { get; private set; }
    internal Settings.AppAppearanceSectionView? AppAppearanceSectionView { get; private set; }
    internal Settings.AppPermissionsSectionView? AppPermissionsSectionView { get; private set; }
    internal Settings.AppPrivacySectionView? AppPrivacySectionView { get; private set; }
    internal Settings.AppRecordingsSectionView? AppRecordingsSectionView { get; private set; }
    internal Settings.AppBackupSectionView? AppBackupSectionView { get; private set; }
    internal Settings.AppUpdatesLicensesSectionView? AppUpdatesLicensesSectionView { get; private set; }
    internal Settings.DiagnosticsSectionView? DiagnosticsSectionView { get; private set; }

    internal Settings.DictationEngineSectionView EnsureEngineSectionView(out bool created)
    {
        if (EngineSectionView is not null)
        {
            created = false;
            return EngineSectionView;
        }

        created = true;
        EngineSectionView = new Settings.DictationEngineSectionView(Host);
        DictationEngineSlot.Children.Add(EngineSectionView);
        return EngineSectionView;
    }

    internal Settings.DictationMicrophoneSectionView EnsureMicrophoneSectionView(out bool created)
    {
        if (MicrophoneSectionView is not null)
        {
            created = false;
            return MicrophoneSectionView;
        }

        created = true;
        MicrophoneSectionView = new Settings.DictationMicrophoneSectionView(Host);
        DictationMicrophoneSlot.Children.Add(MicrophoneSectionView);
        return MicrophoneSectionView;
    }

    internal Settings.DictationLivePreviewSectionView EnsureLivePreviewSectionView(out bool created)
    {
        if (LivePreviewSectionView is not null)
        {
            created = false;
            return LivePreviewSectionView;
        }

        created = true;
        LivePreviewSectionView = new Settings.DictationLivePreviewSectionView(Host);
        DictationLivePreviewSlot.Children.Add(LivePreviewSectionView);
        return LivePreviewSectionView;
    }

    internal Settings.DictationPillSectionView EnsurePillSectionView(out bool created)
    {
        if (PillSectionView is not null)
        {
            created = false;
            return PillSectionView;
        }

        created = true;
        PillSectionView = new Settings.DictationPillSectionView(Host);
        DictationPillSlot.Children.Add(PillSectionView);
        return PillSectionView;
    }

    internal Settings.DictationChimesSectionView EnsureChimesSectionView(out bool created)
    {
        if (ChimesSectionView is not null)
        {
            created = false;
            return ChimesSectionView;
        }

        created = true;
        ChimesSectionView = new Settings.DictationChimesSectionView(Host);
        DictationChimesSlot.Children.Add(ChimesSectionView);
        return ChimesSectionView;
    }

    internal Settings.DictationClipboardSectionView EnsureClipboardSectionView(out bool created)
    {
        if (ClipboardSectionView is not null)
        {
            created = false;
            return ClipboardSectionView;
        }

        created = true;
        ClipboardSectionView = new Settings.DictationClipboardSectionView(Host);
        DictationClipboardSlot.Children.Add(ClipboardSectionView);
        return ClipboardSectionView;
    }

    internal Settings.KeybindsSectionView EnsureKeybindsSectionView(out bool created)
    {
        if (KeybindsSectionView is not null)
        {
            created = false;
            return KeybindsSectionView;
        }

        created = true;
        KeybindsSectionView = new Settings.KeybindsSectionView(Host);
        KeybindsSlot.Children.Add(KeybindsSectionView);
        return KeybindsSectionView;
    }

    internal Settings.TranscribeFileSectionView EnsureTranscribeFileSectionView(out bool created)
    {
        if (TranscribeFileSectionView is not null)
        {
            created = false;
            return TranscribeFileSectionView;
        }

        created = true;
        TranscribeFileSectionView = new Settings.TranscribeFileSectionView(Host);
        TranscribeFileSlot.Children.Add(TranscribeFileSectionView);
        return TranscribeFileSectionView;
    }

    internal Settings.AiPolishSectionView EnsureAiPolishSectionView(out bool created)
    {
        if (AiPolishSectionView is not null)
        {
            created = false;
            return AiPolishSectionView;
        }

        created = true;
        AiPolishSectionView = new Settings.AiPolishSectionView(Host);
        AiPolishSlot.Children.Add(AiPolishSectionView);
        return AiPolishSectionView;
    }

    internal Settings.AppAppearanceSectionView EnsureAppAppearanceSectionView(out bool created)
    {
        if (AppAppearanceSectionView is not null)
        {
            created = false;
            return AppAppearanceSectionView;
        }

        created = true;
        AppAppearanceSectionView = new Settings.AppAppearanceSectionView(Host);
        AppAppearanceSlot.Children.Add(AppAppearanceSectionView);
        return AppAppearanceSectionView;
    }

    internal Settings.AppPermissionsSectionView EnsureAppPermissionsSectionView(out bool created)
    {
        if (AppPermissionsSectionView is not null)
        {
            created = false;
            return AppPermissionsSectionView;
        }

        created = true;
        AppPermissionsSectionView = new Settings.AppPermissionsSectionView(Host);
        AppPermissionsSlot.Children.Add(AppPermissionsSectionView);
        return AppPermissionsSectionView;
    }

    internal Settings.AppPrivacySectionView EnsureAppPrivacySectionView(out bool created)
    {
        if (AppPrivacySectionView is not null)
        {
            created = false;
            return AppPrivacySectionView;
        }

        created = true;
        AppPrivacySectionView = new Settings.AppPrivacySectionView(Host);
        AppPrivacySlot.Children.Add(AppPrivacySectionView);
        return AppPrivacySectionView;
    }

    internal Settings.AppRecordingsSectionView EnsureAppRecordingsSectionView(out bool created)
    {
        if (AppRecordingsSectionView is not null)
        {
            created = false;
            return AppRecordingsSectionView;
        }

        created = true;
        AppRecordingsSectionView = new Settings.AppRecordingsSectionView(Host);
        AppRecordingsSlot.Children.Add(AppRecordingsSectionView);
        return AppRecordingsSectionView;
    }

    internal Settings.AppBackupSectionView EnsureAppBackupSectionView(out bool created)
    {
        if (AppBackupSectionView is not null)
        {
            created = false;
            return AppBackupSectionView;
        }

        created = true;
        AppBackupSectionView = new Settings.AppBackupSectionView(Host);
        AppBackupSlot.Children.Add(AppBackupSectionView);
        return AppBackupSectionView;
    }

    internal Settings.AppUpdatesLicensesSectionView EnsureAppUpdatesLicensesSectionView(out bool created)
    {
        if (AppUpdatesLicensesSectionView is not null)
        {
            created = false;
            return AppUpdatesLicensesSectionView;
        }

        created = true;
        AppUpdatesLicensesSectionView = new Settings.AppUpdatesLicensesSectionView(Host);
        AppUpdatesLicensesSlot.Children.Add(AppUpdatesLicensesSectionView);
        return AppUpdatesLicensesSectionView;
    }

    internal Settings.DiagnosticsSectionView EnsureDiagnosticsSectionView(out bool created)
    {
        if (DiagnosticsSectionView is not null)
        {
            created = false;
            return DiagnosticsSectionView;
        }

        created = true;
        DiagnosticsSectionView = new Settings.DiagnosticsSectionView(Host);
        DiagnosticsSlot.Children.Add(DiagnosticsSectionView);
        return DiagnosticsSectionView;
    }

    internal object? FindNamedInLoadedSections(string name)
    {
        if (FindName(name) is { } shellMatch)
        {
            return shellMatch;
        }

        UserControl?[] views =
        [
            EngineSectionView,
            MicrophoneSectionView,
            LivePreviewSectionView,
            PillSectionView,
            ChimesSectionView,
            ClipboardSectionView,
            KeybindsSectionView,
            TranscribeFileSectionView,
            AiPolishSectionView,
            AiPolishSectionView?.KeyView,
            AiPolishSectionView?.ModelView,
            AiPolishSectionView?.OllamaPanel,
            AppAppearanceSectionView,
            AppPermissionsSectionView,
            AppPrivacySectionView,
            AppRecordingsSectionView,
            AppBackupSectionView,
            AppUpdatesLicensesSectionView,
            DiagnosticsSectionView,
        ];

        foreach (var view in views)
        {
            if (view?.FindName(name) is { } match)
            {
                return match;
            }
        }

        // Each step of the file page has names of its own.
        return TranscribeFileSectionView?.TranscribeFilePage is { } file ? file.FindName(name) ?? file.DoneStep.FindName(name) : null;
    }

    internal void Detach()
    {
        if (_visibilityCallbackToken != 0)
        {
            SettingsPage.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
    }

    private void AppTab_Click(object sender, RoutedEventArgs e) => Host.AppTab_Click(sender, e);

    private void DictationTab_Click(object sender, RoutedEventArgs e) => Host.DictationTab_Click(sender, e);

    private void SettingsTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) => Host.SettingsTabStrip_SizeChanged(sender, e);
}
