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
            // The decision is under test, not the live time limit, which a busy machine can overrun.
            readBudget: TimeSpan.FromSeconds(30));
        return (await reader.ReadSelfMuteAsync(call)).State;
    }

    private sealed class Microphone(IReadOnlyList<ActiveCaptureProcess> users) : ICaptureSessionSource
    {
        public Task<IReadOnlyList<ActiveCaptureProcess>> GetActiveCaptureProcessesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(users);
    }
}
