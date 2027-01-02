using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand page for <see cref="MeetingsPage"/>.</summary>
public sealed partial class MeetingsPageView : UserControl
{
    private long _visibilityCallbackToken;

    public MeetingsPageView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        Visibility = MeetingsPage.Visibility;
        _visibilityCallbackToken = MeetingsPage.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (_, _) =>
            {
                Visibility = MeetingsPage.Visibility;
                if (MeetingsPage.Visibility == Visibility.Collapsed)
                {
                    Host.ResetMeetingSummaryChoicesDisclosure();
                }
            });
    }

    internal MainWindow Host { get; }

    internal void Detach()
    {
        Host.ResetMeetingSummaryChoicesDisclosure();
        if (_visibilityCallbackToken != 0)
        {
            MeetingsPage.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
    }

    private void SettingsTabStrip_SizeChanged(object sender, SizeChangedEventArgs e) =>
        Host.SettingsTabStrip_SizeChanged(sender, e);

    private void MeetingsTab_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingsTab_Click(sender, e);

    private void GoToMeetingsGeneralTabButton_Click(object sender, RoutedEventArgs e) =>
        Host.GoToMeetingsGeneralTabButton_Click(sender, e);

    private void NoteAppsObsidianButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsObsidianButton_Click(sender, e);

    private void NoteAppsNotionButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsNotionButton_Click(sender, e);

    private void NoteAppsOneNoteButton_Click(object sender, RoutedEventArgs e) =>
        Host.NoteAppsOneNoteButton_Click(sender, e);

    private void OpenMicrophonePrivacyButton_Click(object sender, RoutedEventArgs e) =>
        Host.OpenMicrophonePrivacyButton_Click(sender, e);

    private void MeetingsViewHistoryButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingsViewHistoryButton_Click(sender, e);

    private void PauseDictationDuringMeetingsToggle_Toggled(object sender, RoutedEventArgs e) =>
        Host.PauseDictationDuringMeetingsToggle_Toggled(sender, e);

    private void WriteSummaryWhenMeetingEndsToggle_Toggled(object sender, RoutedEventArgs e) =>
        Host.WriteSummaryWhenMeetingEndsToggle_Toggled(sender, e);

    private void LiveWordsDuringMeetingsToggle_Toggled(object sender, RoutedEventArgs e) =>
        Host.LiveWordsDuringMeetingsToggle_Toggled(sender, e);

    private void CallDetectionOffButton_Click(object sender, RoutedEventArgs e) =>
        Host.CallDetectionOffButton_Click(sender, e);

    private void CallDetectionAskButton_Click(object sender, RoutedEventArgs e) =>
        Host.CallDetectionAskButton_Click(sender, e);

    private void CallDetectionAutoStartButton_Click(object sender, RoutedEventArgs e) =>
        Host.CallDetectionAutoStartButton_Click(sender, e);

    private void RecordingOverlayMaxStealthButton_Click(object sender, RoutedEventArgs e) =>
        _ = Host.SaveRecordingOverlayModeAsync(MeetingOverlayMode.MaxStealth);

    private void RecordingOverlayFloatingPillButton_Click(object sender, RoutedEventArgs e) =>
        _ = Host.SaveRecordingOverlayModeAsync(MeetingOverlayMode.FloatingPill);

    private void RecordingOverlayNotesButton_Click(object sender, RoutedEventArgs e) =>
        _ = Host.SaveRecordingOverlayModeAsync(MeetingOverlayMode.NotesOverlay);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) =>
        Host.SettingRow_Tapped(sender, e);

    private void RecordOnlyMyVoiceSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Host.RecordOnlyMyVoiceSwitch_Toggled(sender, e);

    private void FollowCallMuteSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Host.FollowCallMuteSwitch_Toggled(sender, e);

    private void AddCallAppButton_Click(object sender, RoutedEventArgs e) =>
        Host.AddCallAppButton_Click(sender, e);

    private void MeetingSummaryChangeButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryChangeButton_Click(sender, e);

    private void MeetingSummaryCredentialLinkButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryCredentialLinkButton_Click(sender, e);

    private void MeetingSummaryProviderComboBox_DropDownOpened(object sender, object e) =>
        Host.MeetingSummaryProviderComboBox_DropDownOpened(sender, e);

    private void MeetingSummaryProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Host.MeetingSummaryProviderComboBox_SelectionChanged(sender, e);
        Host.RefreshMeetingAboutYouVisibility();
        Host.RefreshMeetingSummaryCardFromControls();
    }

    private void MeetingSummaryEgMDownloadButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryEgMDownloadButton_Click(sender, e);

    private void MeetingSummaryEgMCancelButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryEgMCancelButton_Click(sender, e);

    private void MeetingSummaryEgMRemoveButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryEgMRemoveButton_Click(sender, e);

    private void MeetingSummaryField_LostFocus(object sender, RoutedEventArgs e)
    {
        Host.MeetingSummaryField_LostFocus(sender, e);
        Host.RefreshMeetingSummaryCardFromControls();
    }

    private void MeetingTranscriptEngineChangeButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingTranscriptEngineChangeButton_Click(sender, e);

    private void MeetingTranscriptLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Host.MeetingTranscriptLanguageComboBox_SelectionChanged(sender, e);
}
