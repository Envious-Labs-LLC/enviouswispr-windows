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

    private void DismissMeetingsIntroButton_Click(object sender, RoutedEventArgs e) =>
        Host.DismissMeetingsIntroButton_Click(sender, e);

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

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) =>
        Host.SettingRow_Tapped(sender, e);

    private void FollowCallMuteSwitch_Toggled(object sender, RoutedEventArgs e) =>
        Host.FollowCallMuteSwitch_Toggled(sender, e);

    private void AddCallAppButton_Click(object sender, RoutedEventArgs e) =>
        Host.AddCallAppButton_Click(sender, e);

    private void MeetingSummaryChangeButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryChangeButton_Click(sender, e);

    private void MeetingSummaryCredentialLinkButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummaryCredentialLinkButton_Click(sender, e);

    private void MeetingSummaryProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Host.MeetingSummaryProviderComboBox_SelectionChanged(sender, e);
        Host.RefreshMeetingAboutYouVisibility();
        Host.RefreshMeetingSummaryCardFromControls();
    }

    private void MeetingSummaryField_LostFocus(object sender, RoutedEventArgs e)
    {
        Host.MeetingSummaryField_LostFocus(sender, e);
        Host.RefreshMeetingSummaryCardFromControls();
    }

    private void MeetingTranscriptEngineChangeButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingTranscriptEngineChangeButton_Click(sender, e);

    private void MeetingTranscriptLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Host.MeetingTranscriptLanguageComboBox_SelectionChanged(sender, e);

    private void MeetingsRecordingNoticeCheckBox_Checked(object sender, RoutedEventArgs e) => Host.MeetingsRecordingNoticeCheckBox_Checked(sender, e);

    private void MeetingsRecordingNoticeStartButton_Click(object sender, RoutedEventArgs e) => Host.MeetingsRecordingNoticeStartButton_Click(sender, e);
}
