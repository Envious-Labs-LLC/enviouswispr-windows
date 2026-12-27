using System.Runtime.InteropServices;
using System.Windows.Forms;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Pipeline;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A test that brings its own window to the front and pastes into it, so it never starts on a person at work.</summary>
public sealed class OwnWindowFactAttribute : FactAttribute
{
    public const string AskVariable = "ENVIOUSWISPR_RUN_WINDOW_TESTS";

    public OwnWindowFactAttribute()
    {
        // GitHub always runs these; a window that cannot take the front fails there rather than skipping.
        if (Environment.GetEnvironmentVariable("CI") != "true" && Environment.GetEnvironmentVariable(AskVariable) != "1")
        {
            Skip = $"Not run here: takes the front and pastes into its own window. On a PC set {AskVariable}=1.";
        }
    }
}

/// <summary>The real delivery against a window of the test's own. Ref: #759.</summary>
[Collection("SystemClipboard")]
public sealed class OwnWindowDeliveryTests
{
    private const string Words = "dictated words";

    [OwnWindowFact]
    public async Task DictatedWordsStayOutOfAPasswordBox()
    {
        using var window = OwnWindow.Open(new Field { UseSystemPasswordChar = true });

        var result = await window.DeliverAsync(Words);

        Assert.True(result.RefusalReason == TextDeliveryRefusalReason.ProtectedField && window.Text.Length == 0,
            $"A password box is no longer refused as one ({result.RefusalReason}, {window.Text.Length} characters typed).");
    }

    [OwnWindowFact]
    public async Task SeveralLinesAreNotPastedIntoATerminal()
    {
        using var window = OwnWindow.Open(new Field { Multiline = true });

        // The window reports a terminal's program name; no terminal is started.
        var result = await window.DeliverAsync("echo one\r\necho two", programName: "pwsh");

        Assert.True(result.RefusalReason == TextDeliveryRefusalReason.UnsafeMultilineTarget && window.Text.Length == 0,
            $"Several dictated lines can run in a terminal as commands ({result.RefusalReason}).");
    }

    [OwnWindowFact]
    public async Task AWriteThatCannotBeReadBackIsNotFollowedByAPaste()
    {
        using var window = OwnWindow.Open(new Field { IgnoresWrites = true });

        var result = await window.DeliverAsync(Words);

        Assert.True(
            result.Route == TextDeliveryRoute.UiAutomationValue &&
            result.RefusalReason == TextDeliveryRefusalReason.DirectWriteUnverified &&
            window.Pastes == 0,
            $"Words can be inserted twice: a paste followed a direct write ({result.Route}, {result.RefusalReason}).");
    }

    /// <summary>Writing the whole value emptied the box's Undo, so Ctrl+Z did nothing after a dictation (#758).</summary>
    [OwnWindowFact]
    public async Task CtrlZTakesOutTheLastDictationAlone()
    {
        using var window = OwnWindow.Open(new Field());
        await window.DeliverAsync("first ");
        var kept = window.Text;
        await window.DeliverAsync(Words);

        window.Undo();

        Assert.True(kept.Length > 0 && window.Text == kept,
            $"Ctrl+Z no longer takes out the last dictation alone ({window.Text.Length} characters left, {kept.Length} expected).");
    }

    /// <summary>Adding at the caret obeys the box's length limit, which would cut the words without saying.</summary>
    [OwnWindowFact]
    public async Task ABoxLengthLimitDoesNotCutTheDictatedWords()
    {
        using var window = OwnWindow.Open(new Field { MaxLength = 5 });

        await window.DeliverAsync(Words);

        Assert.True(window.Text.Contains(Words, StringComparison.Ordinal),
            $"Dictated words were cut at the box's length limit ({window.Text.Length} of {Words.Length} characters).");
    }

    /// <summary>A box without scrolling takes only as many added words as it can show.</summary>
    [OwnWindowFact]
    public async Task ABoxThatDoesNotScrollGetsAllTheDictatedWords()
    {
        using var window = OwnWindow.Open(new Field { DoesNotScroll = true, Width = 40 });

        await window.DeliverAsync(Words);

        Assert.True(window.Text.Contains(Words, StringComparison.Ordinal),
            $"Dictated words were cut at the edge of a box that does not scroll ({window.Text.Length} of {Words.Length} characters).");
    }

    /// <summary>An edit box that counts its pastes and can drop a value written straight into it.</summary>
    private sealed class Field : TextBox
    {
        private const int WmSetText = 0x000C;
        private const int WmPaste = 0x0302;
        private const int EmReplaceSel = 0x00C2;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool IgnoresWrites { get; init; }

        public int Pastes { get; private set; }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool DoesNotScroll { get; init; }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                if (DoesNotScroll)
                {
                    parameters.Style &= ~0x0080; // ES_AUTOHSCROLL
                }

                return parameters;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmPaste)
            {
                Pastes++;
            }

            if (m.Msg is WmSetText or EmReplaceSel && IgnoresWrites && Visible)
            {
                m.Result = 1;
                return;
            }

            base.WndProc(ref m);
        }
    }

    /// <summary>One window on its own thread, in front; the person's clipboard is given back when it closes.</summary>
    private sealed class OwnWindow : IDisposable
    {
        private readonly WindowsTextDeliverySafetyTests.ClipboardGuard _clipboard;
        private readonly Thread _thread;
        private readonly Field _field;
        private readonly Form _form;
        private readonly nint _handle;

        private OwnWindow(WindowsTextDeliverySafetyTests.ClipboardGuard clipboard, Thread thread, Form form, Field field, nint handle) =>
            (_clipboard, _thread, _form, _field, _handle) = (clipboard, thread, form, field, handle);

        public string Text => (string)_form.Invoke(() => _field.Text);

        public int Pastes => (int)_form.Invoke(() => _field.Pastes);

        public void Undo() => _form.Invoke(_field.Undo);

        public static OwnWindow Open(Field field)
        {
            var clipboard = WindowsTextDeliverySafetyTests.ClipboardGuard.Capture();
            var shown = new TaskCompletionSource<(Form, nint)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                using var form = new Form
                {
                    Text = "EnviousWispr delivery test",
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(100, 100),
                    TopMost = true,
                };
                form.Controls.Add(field);
                form.Shown += (_, _) =>
                {
                    TakeTheFront(form.Handle);
                    form.Activate();
                    field.Focus();
                    shown.SetResult((form, form.Handle));
                };
                Application.Run(form);
            })
            { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var (window, handle) = shown.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var opened = new OwnWindow(clipboard, thread, window, field, handle);
            SpinWait.SpinUntil(() => GetForegroundWindow() == handle, TimeSpan.FromSeconds(2));
            return opened;
        }

        public async Task<DeliveryResult> DeliverAsync(string text, string? programName = null)
        {
            // The paste keys go to the captured window, so nothing is delivered unless that is this one.
            var captured = new WindowsForegroundTargetProvider().CaptureForegroundTarget();
            if (captured is not { } target || target.Value != _handle)
            {
                Dispose();
                _ = GetWindowThreadProcessId(GetForegroundWindow(), out var other);
                Assert.Fail($"The test window could not take the front (process {other} has it), so nothing was delivered.");
                return null!;
            }

            using var adapter = new WindowsTextTargetAdapter();
            var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(new TextDeliveryRequest(
                new ProcessedText(DictationSessionId.Create(), text),
                programName is null ? target : target with { ProcessName = programName },
                "en",
                TextDeliveryOptions.Default with { SmartInsertionEnabled = false },
                SnippetExpanded: false));
            await adapter.DrainPendingCleanupAsync(TimeSpan.FromSeconds(3));
            return result;
        }

        public void Dispose()
        {
            if (_thread.IsAlive)
            {
                _form.Invoke(_form.Close);
                _thread.Join(TimeSpan.FromSeconds(5));
                _clipboard.Dispose();
            }
        }

        // Windows refuses the front to a process that sent no input, above all while a pop-up holds it. No key and no
        // click: a mouse move of no distance, sharing the front thread's input, then minimise and restore.
        private static void TakeTheFront(nint window)
        {
            mouse_event(0x0001, 0, 0, 0, 0);
            var front = GetForegroundWindow();
            var frontThread = front == 0 ? 0 : GetWindowThreadProcessId(front, out _);
            var own = GetCurrentThreadId();
            var attached = frontThread != 0 && frontThread != own && AttachThreadInput(own, frontThread, true);
            _ = SetForegroundWindow(window);
            if (attached)
            {
                _ = AttachThreadInput(own, frontThread, false);
            }

            if (GetForegroundWindow() != window)
            {
                _ = ShowWindow(window, 6); // minimise
                _ = ShowWindow(window, 9); // restore
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, nint extra);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool join);
}
