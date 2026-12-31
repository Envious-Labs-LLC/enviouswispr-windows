using EnviousWispr.App.Controls;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>The Fast Bluetooth Mode switches on Settings &gt; Dictation &gt; Microphone. Ref: #840.</summary>
public sealed partial class MainWindow
{
    private IReadOnlyList<FastBluetoothHeadset> _fastBluetoothHeadsets = [];
    private AudioDeviceId? _heldHeadset;

    /// <summary>Which headset the app is keeping ready right now, for the status line.</summary>
    public void SetHeldHeadset(AudioDeviceId? deviceId)
    {
        _heldHeadset = deviceId;
        RefreshFastBluetoothStatus();
    }

    private void RefreshFastBluetoothRows()
    {
        if (FastBluetoothBlock is null || FastBluetoothToggle is null || FastBluetoothNameText is null ||
            FastBluetoothOtherList is null)
        {
            return;
        }

        _fastBluetoothHeadsets = FastBluetoothHeadsetList.Build(
            _activeMicrophones,
            _settings.FastBluetoothHeadsets,
            _settings.PreferredMicrophoneId);
        FastBluetoothBlock.Visibility = _fastBluetoothHeadsets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_fastBluetoothHeadsets.Count == 0)
        {
            FastBluetoothOtherList.Children.Clear();
            return;
        }

        var main = _fastBluetoothHeadsets[0];
        FastBluetoothNameText.Text = main.Name;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(FastBluetoothToggle, main.Name);
        FastBluetoothToggle.Tag = main;
        FastBluetoothToggle.IsOn = _session.Settings.IsFastBluetoothHeadsetOn(main.Id);
        RefreshOtherHeadsetRows((FastBluetoothHeadset[])[.. _fastBluetoothHeadsets.Skip(1)]);
        RefreshFastBluetoothStatus();
    }

    /// <summary>Rows are rebuilt only when the headsets change, so a switch keeps the keyboard focus.</summary>
    private void RefreshOtherHeadsetRows(IReadOnlyList<FastBluetoothHeadset> others)
    {
        // An empty list still takes the panel's spacing, which left a wider gap under one headset.
        FastBluetoothOtherList.Visibility = others.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = FastBluetoothOtherList.Children.OfType<FastBluetoothHeadsetRow>().ToList();
        if (!rows.Select(row => (row.Switch.Tag as FastBluetoothHeadset)?.Id)
                .SequenceEqual(others.Select(headset => headset.Id), StringComparer.Ordinal))
        {
            FastBluetoothOtherList.Children.Clear();
            rows = [];
            foreach (var _ in others)
            {
                var row = new FastBluetoothHeadsetRow();
                row.Panel.Tapped += SettingRow_Tapped;
                row.Switch.Toggled += FastBluetoothToggle_Toggled;
                rows.Add(row);
                FastBluetoothOtherList.Children.Add(row);
            }
        }

        for (var index = 0; index < others.Count; index++)
        {
            rows[index].Show(others[index], _session.Settings.IsFastBluetoothHeadsetOn(others[index].Id));
        }
    }

    private void RefreshFastBluetoothStatus()
    {
        if (FastBluetoothStatusText is null || _fastBluetoothHeadsets.Count == 0)
        {
            return;
        }

        var main = _fastBluetoothHeadsets[0];
        var ready = _heldHeadset is { } held &&
            _fastBluetoothHeadsets.Any(headset => headset.Enabled && headset.Id == held.Value);
        var status = ready ? BluetoothTipsCopy.FastModeReady
            : !main.Connected ? BluetoothTipsCopy.FastModeNotConnected
            : main.Enabled ? BluetoothTipsCopy.FastModeWaiting
            : string.Empty;
        SetLiveText(FastBluetoothStatusText, status);
        SetLiveVisibility(FastBluetoothStatusText, status.Length > 0 ? Visibility.Visible : Visibility.Collapsed);
    }

    /// <summary>A headset switch was moved. Filling the rows moves it too, so only a changed choice is saved.</summary>
    internal void FastBluetoothToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle)
        {
            return;
        }

        if (toggle.Tag is not FastBluetoothHeadset headset ||
            toggle.IsOn == _session.Settings.IsFastBluetoothHeadsetOn(headset.Id))
        {
            return;
        }

        _ = SaveFastBluetoothAsync(headset, toggle.IsOn);
    }

    private async Task SaveFastBluetoothAsync(FastBluetoothHeadset headset, bool on)
    {
        var result = await _session.Settings
            .SaveFastBluetoothHeadsetAsync(headset.Id, headset.Name, on)
            .ConfigureAwait(true);
        if (!result.Saved)
        {
            ShowSettingsRefusal(result.Refusal!.Value);
            RefreshFastBluetoothRows();
            return;
        }

        PublishSettings();
    }
}
