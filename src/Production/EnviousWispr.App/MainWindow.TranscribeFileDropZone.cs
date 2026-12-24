using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App;

/// <summary>What the file page's drop zone shows while the pointer is over it.</summary>
public sealed partial class MainWindow
{
    internal void TranscribeFileDropZone_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _transcribeFileDropZoneHovering = true;
        UpdateTranscribeDropZoneVisualState();
    }

    internal void TranscribeFileDropZone_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _transcribeFileDropZoneHovering = false;
        UpdateTranscribeDropZoneVisualState();
    }

    internal void TranscribeFileDropZone_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _transcribeFileDropZoneHovering = false;
        UpdateTranscribeDropZoneVisualState();
    }
}
