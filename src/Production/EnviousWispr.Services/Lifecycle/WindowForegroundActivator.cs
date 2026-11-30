using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Lifecycle;

/// <summary>Restores a minimized window and brings it to the foreground using the shared Win32 focus helper.</summary>
public static class WindowForegroundActivator
{
    public static bool TryRestoreAndFocus(nint windowHandle) =>
        WindowsWindowIdentity.TryRestoreAndFocus(windowHandle);
}
