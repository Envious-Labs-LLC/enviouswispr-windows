using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Shell;

/// <summary>
/// Words by the Unicode word rules Windows ships, so that a language written without spaces is counted in words
/// and not in characters. Close to the Mac's count, not always the same. Ref: #845.
/// </summary>
public static class WindowsWordCount
{
    private const int WordIterator = 1;

    // What the rules tag below this is spacing or punctuation.
    private const int FirstWordTag = 100;

    private const int Done = -1;

    public static int Count(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return (int)Total([text]);
    }

    public static long Total(IEnumerable<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var status = 0;
        // No locale: the rules follow each text's own script.
        var iterator = ubrk_open(WordIterator, IntPtr.Zero, IntPtr.Zero, 0, ref status);
        Check(status);
        try
        {
            long words = 0;
            foreach (var text in texts)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                // The iterator reads the text where it lies, so the copy stays until the last boundary.
                var copy = Marshal.StringToHGlobalUni(text);
                try
                {
                    status = 0;
                    ubrk_setText(iterator, copy, text.Length, ref status);
                    Check(status);
                    _ = ubrk_first(iterator);
                    while (ubrk_next(iterator) != Done)
                    {
                        if (ubrk_getRuleStatus(iterator) >= FirstWordTag)
                        {
                            words++;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(copy);
                }
            }

            return words;
        }
        finally
        {
            ubrk_close(iterator);
        }
    }

    // Above zero is an error; below is a warning.
    private static void Check(int status)
    {
        if (status > 0)
        {
            throw new InvalidOperationException($"Windows could not count words ({status}).");
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ubrk_open(int type, IntPtr locale, IntPtr text, int length, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ubrk_setText(IntPtr iterator, IntPtr text, int length, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ubrk_first(IntPtr iterator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ubrk_next(IntPtr iterator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ubrk_getRuleStatus(IntPtr iterator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ubrk_close(IntPtr iterator);
}
