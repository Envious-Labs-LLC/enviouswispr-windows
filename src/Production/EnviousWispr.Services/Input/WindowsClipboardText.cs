namespace EnviousWispr.Services.Input;

/// <summary>What the rest of the app may do with the clipboard outside the delivery route: read plain text, and copy it for a button.</summary>
/// <remarks>
/// PUBLIC ON ITS OWN rather than by opening the delivery class, whose other members borrow and restore
/// the clipboard and belong to the delivery route alone.
/// </remarks>
public static class WindowsClipboardText
{
    /// <inheritdoc cref="WindowsClipboardPaste.TryReadTextAsync"/>
    public static Task<string?> TryReadAsync(CancellationToken cancellationToken) =>
        WindowsClipboardPaste.TryReadTextAsync(cancellationToken);

    /// <summary>
    /// Puts text on the clipboard for a copy button: true once it is there to stay, false when another program
    /// kept the clipboard busy through every try. Say "Copied" only after true.
    /// </summary>
    public static Task<bool> TryCopyAsync(string text) => WindowsClipboardPaste.TryCopyTextAsync(text);
}
