using EnviousWispr.Core.Meetings;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Shell;
using Window = (string Program, string Title, EnviousWispr.Core.Meetings.CallSelfMuteState Button);

namespace EnviousWispr.Architecture.Tests;

// Part of the mute-following class so these run one at a time with the tests that set the override variable.
public sealed partial class Wave7BEnviousMeetMuteAndClarityTests
{
    private static readonly Window MeetMuted = ("chrome", "Meet - abc-defg-hij", CallSelfMuteState.Muted);
    private static readonly Window ZoomMuted = ("zoom", "Zoom Meeting", CallSelfMuteState.Muted);

    [Fact]
    public async Task ABrowserCallIsReadWithOtherWindowsOpenButNotWithASecondCallOrSecondMicrophoneUser()
    {
        var meet = new DetectedCallSignal("Google Meet", "chrome", IsBrowser: true, ProcessId: 100, HasCrossWindowAmbiguity: true);
        Window plain = ("chrome", "New Tab", CallSelfMuteState.Unknown);
        Window lobby = ("chrome", "Meet - xyz-abcd-efg", CallSelfMuteState.Unknown);

        Assert.Equal(CallSelfMuteState.Muted, await ReadMuteAsync(meet, ["chrome"], MeetMuted, plain));
        Assert.Equal(CallSelfMuteState.Unknown, await ReadMuteAsync(meet, ["chrome"], MeetMuted, lobby));
        Assert.Equal(CallSelfMuteState.Unknown, await ReadMuteAsync(meet, ["chrome", "chrome"], MeetMuted));
    }

    [Theory]
    [InlineData("discord", CallSelfMuteState.Muted, CallSelfMuteState.Muted)]
    [InlineData("discord", CallSelfMuteState.Unmuted, CallSelfMuteState.Unmuted)]
    [InlineData("discord", CallSelfMuteState.Unknown, CallSelfMuteState.Unknown)]
    [InlineData("cpthost", CallSelfMuteState.Unmuted, CallSelfMuteState.Unmuted)]
    [InlineData("msedge", CallSelfMuteState.Unknown, CallSelfMuteState.Unknown)]
    [InlineData("obs64", CallSelfMuteState.Unknown, CallSelfMuteState.Muted)]
    public async Task TheMicrophoneIsSilencedOnlyWhenEveryCallProgramAndBrowserHoldingItShowsMuted(
        string other,
        CallSelfMuteState otherButton,
        CallSelfMuteState expected)
    {
        var zoom = new DetectedCallSignal("Zoom", "zoom", IsBrowser: false, ProcessId: 100);

        var read = await ReadMuteAsync(zoom, ["zoom", other], ZoomMuted, (other, "general", otherButton));

        Assert.Equal(expected, read);
    }

    // When this fails, a person who is muted in the Teams app is recorded (#914).
    [Theory]
    [InlineData(CallSelfMuteState.Muted, "Unmute mic")]
    [InlineData(CallSelfMuteState.Unmuted, "Mute mic (Ctrl+Shift+M)")]
    [InlineData(CallSelfMuteState.Unknown, "Mikrofon")]
    [InlineData(CallSelfMuteState.Unknown, "Unmute mic", "Mute mic")]
    public async Task TheTeamsAppsMuteButtonIsReadHoweverDeepItSits(CallSelfMuteState expected, params string[] callWindows)
    {
        using var teams = new TeamsWindows(callWindows);
        var reader = new WindowsCallMuteReader(
            new Microphone([new ActiveCaptureProcess(200, "ms-teams")]),
            captureMuteProbe: null,
            timeProvider: null,
            // The window belongs to another process than the one on the microphone, as in the real app.
            visibleWindows: () => teams.Handles
                .Select(handle => new WindowsVisibleWindowSource.EnumeratedWindowInfo(handle, 100, "ms-teams", "Meeting"))
                .ToList(),
            inspectWindow: null,
            readBudget: TimeSpan.FromSeconds(30));

        var read = await reader.ReadSelfMuteAsync(new DetectedCallSignal("Microsoft Teams", "ms-teams", IsBrowser: false, ProcessId: 200));

        Assert.Equal(expected, read.State);
    }

    // When this fails, a person who is muted in Teams in a browser is recorded.
    [Theory]
    [InlineData(CallSelfMuteState.Muted, "mic-button", "Unmute mic")]
    [InlineData(CallSelfMuteState.Unmuted, "mic-button", "Mute mic (Ctrl+Shift+M)")]
    [InlineData(CallSelfMuteState.Muted, "microphone-button", "Unmute mic (Ctrl+Shift+M)")]
    public async Task BrowserTeamsMuteButtonDeepInThePageIsRead(CallSelfMuteState expected, string id, string label) =>
        Assert.Equal(expected, await ReadBrowserTeamsAsync((id, label), ("hangup-button", "Leave")));

    [Fact]
    public async Task BrowserTeamsWithoutLeaveButtonIsUnknown() =>
        Assert.Equal(CallSelfMuteState.Unknown, await ReadBrowserTeamsAsync(("mic-button", "Unmute mic")));

    [Fact]
    public async Task BrowserTeamsWithTwoMicButtonsIsUnknown() =>
        Assert.Equal(CallSelfMuteState.Unknown, await ReadBrowserTeamsAsync(
            ("mic-button", "Unmute mic"), ("microphone-button", "Unmute mic"), ("hangup-button", "Leave")));

    private static async Task<CallSelfMuteState> ReadBrowserTeamsAsync(params (string Id, string Label)[] buttons)
    {
        using var page = new TeamsWindows(12, [buttons]);
        var reader = new WindowsCallMuteReader(
            new Microphone([new ActiveCaptureProcess(200, "chrome")]),
            captureMuteProbe: null,
            timeProvider: null,
            visibleWindows: () => page.Handles
                .Select(handle => new WindowsVisibleWindowSource.EnumeratedWindowInfo(handle, 200, "chrome", "Microsoft Teams meeting"))
                .ToList(),
            inspectWindow: null,
            readBudget: TimeSpan.FromSeconds(30));
        return (await reader.ReadSelfMuteAsync(new DetectedCallSignal("Microsoft Teams", "chrome", IsBrowser: true, ProcessId: 200))).State;
    }

    [Fact]
    public void ZoomsOwnWordsInOtherLanguagesAreRead()
    {
        // Unmute words first (the person is muted), then mute words; the last two stay unread on purpose.
        AssertReads(CallSelfMuteState.Muted, "Stummschaltung für Audio aufheben", "Reactivar mi audio", "Rétablir mon audio",
            "Bunyikan audio saya", "Attiva il mio audio", "自分のオーディオをミュート解除する", "내 오디오 음소거 해제", "Wyłącz wyciszenie mojego dźwięku",
            "Ative meu áudio", "Включить мой звук", "Aktivera mitt ljud", "Sesimi aç", "Bỏ tắt tiếng âm thanh của tôi");
        AssertReads(CallSelfMuteState.Unmuted, "Mein Audio stummschalten (Alt+A)", "Silenciar mi audio", "Couper mon audio",
            "Bisukan audio saya", "Disattiva il mio audio", "自分のオーディオをミュートする", "내 오디오 음소거", "Wycisz mój dźwięk",
            "Desative meu áudio", "Выключить мой звук", "Inaktivera mitt ljud", "Sesimi kapat", "Tắt tiếng âm thanh của tôi");
        AssertReads(CallSelfMuteState.Unknown, "解除静音", "Audio inschakelen");
    }

    private static void AssertReads(CallSelfMuteState expected, params string[] buttons) =>
        Assert.All(buttons, button => Assert.Equal(expected, WindowsCallMuteReader.ClassifyControlLabel(button)));

    [Theory]
    [InlineData(true, false, WebLinkResult.Opened, false)]
    [InlineData(false, false, WebLinkResult.Opened, true)]
    [InlineData(false, true, WebLinkResult.NoAnswer, false)]
    public async Task AWebLinkIsOpenedTheOldWayOnlyWhenTheDesktopShellRefuses(
        bool shellOpens,
        bool shellHangs,
        WebLinkResult expected,
        bool expectedOldWay)
    {
        using var released = new ManualResetEventSlim(!shellHangs);
        var oldWay = false;

        var result = await DesktopWebLink.OpenAsync(
            new Uri("https://example.test/?state=a"),
            _ => { released.Wait(); return shellOpens; },
            _ => oldWay = true,
            shellHangs ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromSeconds(30));
        released.Set();

        Assert.Equal(expected, result);
        Assert.Equal(expectedOldWay, oldWay);
    }

    [Fact]
    public void NoWebAddressIsOpenedPastTheOneOwner()
    {
        // A browser the app starts itself is its child, and its call would be silent in a meeting. Named
        // exceptions: Windows' own settings pages, and showing an exported file in its folder.
        var app = Path.Combine(FindRepositoryRoot(), "src", "Production", "EnviousWispr.App");
        foreach (var file in Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories)
                     .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".xaml", StringComparison.Ordinal))
                     .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                    !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            Assert.False(text.Contains("NavigateUri", StringComparison.Ordinal), $"{name} opens a link by itself");
            Assert.False(
                name != "WindowsHistoryExportService.cs" && text.Contains("UseShellExecute = true", StringComparison.Ordinal),
                $"{name} starts something through the shell");
            for (var at = text.IndexOf("LaunchUriAsync(", StringComparison.Ordinal); at >= 0; at = text.IndexOf("LaunchUriAsync(", at + 1, StringComparison.Ordinal))
            {
                Assert.True(
                    text.AsSpan(at, Math.Min(80, text.Length - at)).Contains("\"ms-settings:", StringComparison.Ordinal),
                    $"{name} opens an address other than Windows settings");
            }
        }
    }

    private static async Task<CallSelfMuteState> ReadMuteAsync(DetectedCallSignal call, string[] onMicrophone, params Window[] windows)
    {
        var reader = new WindowsCallMuteReader(
            new Microphone(onMicrophone.Select((name, i) => new ActiveCaptureProcess(100 + i, name)).ToList()),
            captureMuteProbe: null,
            timeProvider: null,
            visibleWindows: () => windows
                .Select((w, i) => new WindowsVisibleWindowSource.EnumeratedWindowInfo(i + 1, 100 + Array.IndexOf(onMicrophone, w.Program), w.Program, w.Title))
                .ToList(),
            inspectWindow: (hwnd, _) => windows[(int)hwnd - 1].Button,
            // A Slack page shows the leave button when its stand-in window has a button to read.
            showsSlackHuddle: (hwnd, _) => windows[(int)hwnd - 1].Button != CallSelfMuteState.Unknown,
            // The decision is under test, not the live time limit, which a busy machine can overrun.
            readBudget: TimeSpan.FromSeconds(30));
        return (await reader.ReadSelfMuteAsync(call)).State;
    }

    /// <summary>Real windows off the screen: one per set of buttons, nested as deep as asked.</summary>
    private sealed class TeamsWindows : IDisposable
    {
        private readonly Thread _thread;
        private System.Windows.Forms.Form? _first;

        /// <summary>The Teams app: one window without a call, as it keeps, then one per button label. It has it at 11.</summary>
        public TeamsWindows(string[] labels)
            : this(11, [.. labels
                .Select(label => new[] { (Id: "microphone-button", Label: label) })
                .Prepend([])])
        {
        }

        public TeamsWindows(int depth, (string Id, string Label)[][] windows)
        {
            var ready = new TaskCompletionSource<IReadOnlyList<IntPtr>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _thread = new Thread(() =>
            {
                try
                {
                    var forms = windows.Select(buttons => Build(depth, buttons)).ToList();
                    _first = forms[0];
                    ready.SetResult(forms.Select(form => form.Handle).ToList());
                    System.Windows.Forms.Application.Run();
                    forms.ForEach(form => form.Dispose());
                }
                catch (Exception exception)
                {
                    ready.TrySetException(exception);
                }
            })
            { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            Handles = ready.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        }

        public IReadOnlyList<IntPtr> Handles { get; }

        public void Dispose()
        {
            _first!.BeginInvoke(System.Windows.Forms.Application.ExitThread);
            _thread.Join(TimeSpan.FromSeconds(10));
        }

        private static OffScreenForm Build(int buttonDepth, (string Id, string Label)[] buttons)
        {
            var form = new OffScreenForm();
            System.Windows.Forms.Control parent = form;
            for (var depth = 1; depth < buttonDepth; depth++)
            {
                var panel = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Fill };
                parent.Controls.Add(panel);
                parent = panel;
            }

            foreach (var (id, label) in buttons)
            {
                parent.Controls.Add(new System.Windows.Forms.Button { Name = id, Text = label, Dock = System.Windows.Forms.DockStyle.Top });
            }

            form.Show();
            return form;
        }
    }

    private sealed class OffScreenForm : System.Windows.Forms.Form
    {
        public OffScreenForm()
        {
            ShowInTaskbar = false;
            StartPosition = System.Windows.Forms.FormStartPosition.Manual;
            Location = new System.Drawing.Point(-4000, -4000);
        }

        protected override bool ShowWithoutActivation => true;
    }

    private sealed class Microphone(IReadOnlyList<ActiveCaptureProcess> users) : ICaptureSessionSource
    {
        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(users);
    }
}
