using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Presentation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Controls;

/// <summary>The switch for one more headset, under the main Fast Bluetooth Mode row. Ref: #840.</summary>
public sealed partial class FastBluetoothHeadsetRow : UserControl
{
    public FastBluetoothHeadsetRow() => InitializeComponent();

    /// <summary>The whole row, so a press anywhere on it moves the switch.</summary>
    internal Panel Panel => Row;

    internal ToggleSwitch Switch => HeadsetToggle;

    internal void Show(FastBluetoothHeadset headset, bool on)
    {
        NameText.Text = headset.Connected ? headset.Name : $"{headset.Name} ({BluetoothTipsCopy.FastModeNotConnected})";
        HeadsetToggle.Tag = headset;
        HeadsetToggle.IsOn = on;
    }
}
