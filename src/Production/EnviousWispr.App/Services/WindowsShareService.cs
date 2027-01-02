using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace EnviousWispr.App.Services;

/// <summary>Hands one text to the Windows share window. Ref: #924.</summary>
internal sealed class WindowsShareService(Window window) : IDisposable
{
    private DataTransferManager? _manager;
    private TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? _answer;

    /// <summary>Opens the share window over this text, as it is now. False when Windows cannot share here.</summary>
    public bool TryShare(string title, string text)
    {
        Forget();
        try
        {
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _manager = DataTransferManagerInterop.GetForWindow(handle);
            _answer = (_, args) =>
            {
                args.Request.Data.Properties.Title = title;
                args.Request.Data.SetText(text);
                // Answered once: a later share brings its own text.
                Forget();
            };
            _manager.DataRequested += _answer;
            DataTransferManagerInterop.ShowShareUIForWindow(handle);
            return true;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            Forget();
            return false;
        }
    }

    public void Dispose() => Forget();

    private void Forget()
    {
        if (_manager is not null && _answer is not null)
        {
            _manager.DataRequested -= _answer;
        }

        _manager = null;
        _answer = null;
    }
}
