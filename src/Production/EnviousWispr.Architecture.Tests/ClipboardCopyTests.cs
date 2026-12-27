using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A copy button's write: tried again while another program holds the clipboard, true only once the text is there (#618).</summary>
[Collection("SystemClipboard")]
public sealed class ClipboardCopyTests
{
    private const int ClipboardBusy = unchecked((int)0x800401D0);

    [Fact]
    public async Task ACopyRefusedTwiceGetsThroughOnTheThirdTry()
    {
        var tries = 0;
        var copied = await WindowsClipboardPaste.TryCopyTextAsync("words", _ =>
        {
            if (++tries < 3)
            {
                Marshal.ThrowExceptionForHR(ClipboardBusy);
            }
        });

        Assert.True(copied);
        Assert.Equal(3, tries);
    }

    [ClipboardFact]
    public async Task AClipboardAnotherProgramKeepsIsAnsweredNotThrown()
    {
        // The real writer against a really held clipboard: its refusal is not the type a button used to catch.
        using var opened = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var held = false;
        var holder = new Thread(() =>
        {
            // HELD THROUGH A WINDOW OF ITS OWN: a hold with no window does not shut out another opener with none, whose
            // close then ends it. Another program can also have it open for an instant, so taking it waits for that.
            var window = new NativeWindow();
            window.CreateHandle(new CreateParams());
            held = SpinWait.SpinUntil(() => OpenClipboard(window.Handle), TimeSpan.FromSeconds(10));
            opened.Set();
            letGo.Wait();
            if (held)
            {
                _ = CloseClipboard();
            }

            window.DestroyHandle();
        });
        holder.Start();
        bool copied;
        try
        {
            opened.Wait();
            Assert.True(held, "The test could not take the clipboard.");
            copied = await WindowsClipboardText.TryCopyAsync("words that must not arrive");
        }
        finally
        {
            letGo.Set();
            holder.Join();
        }

        Assert.False(copied);
    }

    [ClipboardFact]
    public async Task AWriteThatSetsTheTextButCannotKeepItNeverSaysCopied()
    {
        // What a refused flush leaves behind: the text is up, owned by this thread, and would die with the app.
        var before = await OnClipboardThread(() => WindowsClipboardPaste.TrySnapshotClipboard());
        Assert.NotNull(before);
        try
        {
            var tries = 0;
            var copied = await WindowsClipboardPaste.TryCopyTextAsync("words", text =>
            {
                tries++;
                Clipboard.SetDataObject(text, copy: false);
                Marshal.ThrowExceptionForHR(ClipboardBusy);
            });

            Assert.False(copied);
            Assert.Equal(11, tries);
        }
        finally
        {
            await OnClipboardThread(() => WindowsClipboardPaste.TryRestoreClipboard(before!));
        }
    }

    [ClipboardFact]
    public async Task ARealCopyIsPlainTextThatWindowsClipboardHistoryMayKeep()
    {
        const string words = "copied words\r\nsecond line, café";
        var before = await OnClipboardThread(() => WindowsClipboardPaste.TrySnapshotClipboard());
        Assert.NotNull(before);
        try
        {
            Assert.True(await WindowsClipboardText.TryCopyAsync(words));

            var (text, formats) = await OnClipboardThread(
                () => (Clipboard.GetText(), WindowsClipboardPaste.TryGetClipboardFormatNames()));
            Assert.Equal(words, text);
            Assert.NotNull(formats);
            Assert.DoesNotContain("ExcludeClipboardContentFromMonitorProcessing", formats!, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("CanIncludeInClipboardHistory", formats!, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("CanUploadToCloudClipboard", formats!, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            await OnClipboardThread(() => WindowsClipboardPaste.TryRestoreClipboard(before!));
        }
    }

    [Fact]
    public void NoAppFileWritesTheClipboardItself()
    {
        // A button that writes for itself closes the app again the first time another program holds the clipboard.
        var app = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var writers = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            .Where(file => Regex.IsMatch(
                File.ReadAllText(file),
                @"\bClipboard\s*\.\s*(SetContent|SetContentWithOptions|SetDataObject|SetText|SetData|Flush|Clear)\b"))
            .Select(Path.GetFileName)
            .ToArray();

        Assert.Empty(writers);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint window);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    private static Task<T> OnClipboardThread<T>(Func<T> work) => WindowsClipboardPaste.RunOnStaForTestingAsync(work);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
