using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A message on the pill is not wiped, covered or left without a next step. Ref: #699.</summary>
public sealed class PillMessageTests
{
    [Theory]
    [InlineData(TextDeliveryRefusalReason.ElevatedTarget, "Windows blocked the elevated app, so the text was copied only. Press Ctrl+V")]
    [InlineData(TextDeliveryRefusalReason.TargetChanged, "The target changed, so the text was copied only to protect it. Press Ctrl+V")]
    [InlineData(TextDeliveryRefusalReason.UnsupportedTarget, "Automatic paste is unsafe here, so the text was copied only. Press Ctrl+V")]
    [InlineData(TextDeliveryRefusalReason.UnsafeMultilineTarget, "Line breaks can run commands here, so the text was copied only. Paste it yourself")]
    public void ACopiedOnlyLineSaysWhatToDoAndStaysLongEnough(TextDeliveryRefusalReason reason, string sentence)
    {
        var status = DeliveryStatusReport.For(new DeliveryResult(
            DictationSessionId.Create(), Delivered: false, ClipboardFallback: true, RefusalReason: reason));

        Assert.Equal((sentence, DictationOverlayState.Warning, (double?)4.5), (status.Text, status.State, status.DwellSeconds));
    }

    [Theory]
    [InlineData(RecordingNoticeKind.MicMuted, RecordingNoticeKind.None, RecordingNoticeKind.MicMuted)]
    [InlineData(RecordingNoticeKind.MicSilentCalm, RecordingNoticeKind.AutoStopUnavailable, RecordingNoticeKind.MicSilentCalm)]
    [InlineData(RecordingNoticeKind.MicSilentStrong, RecordingNoticeKind.ApproachingCap, RecordingNoticeKind.ApproachingCap)]
    [InlineData(RecordingNoticeKind.ApproachingCap, RecordingNoticeKind.None, RecordingNoticeKind.ApproachingCap)]
    [InlineData(RecordingNoticeKind.None, RecordingNoticeKind.AutoStopUnavailable, RecordingNoticeKind.AutoStopUnavailable)]
    [InlineData(RecordingNoticeKind.AutoStopUnavailable, RecordingNoticeKind.None, RecordingNoticeKind.None)]
    public void ARedrawOfTheRecordingKeepsWhatIsStillTrue(
        RecordingNoticeKind onThePill, RecordingNoticeKind incoming, RecordingNoticeKind expected) =>
        Assert.Equal(expected, OverlayPillCatalog.NoticeAfterRedraw(onThePill, incoming));

    [Fact]
    public void TheWorkingPillComesBackWhenThePassingNoteEnds()
    {
        var pill = new Pill(DictationStatus.Processing("Transcribing locally..."));
        pill.Note();
        pill.Note();
        Assert.True(pill.StillATakes, "a learned card waits under the note too (#714)");
        pill.NoteEnds();
        Assert.False(pill.StillATakes);

        Assert.Equal("Transcribing locally...", pill.Shown?.Text);
    }

    [Theory]
    [InlineData(DictationOverlayState.Hidden)] // the take finished and pasted
    [InlineData(DictationOverlayState.Error)] // the take failed
    public void ATakeThatEndsUnderTheNoteKeepsItsRealEnd(DictationOverlayState end)
    {
        var pill = new Pill(DictationStatus.Processing("Transcribing locally..."));
        pill.Note();
        pill.Show(new DictationStatus("the end", end));
        pill.NoteEnds();

        Assert.Null(pill.Shown);
    }

    [Fact]
    public void AFinishedMessageUnderTheNoteIsNotShownAgain()
    {
        var pill = new Pill(DictationStatus.Success("Copied to your clipboard"));
        pill.Note();
        pill.NoteEnds();

        Assert.Null(pill.Shown);
    }

    // The pill window cannot run in a unit test, so what ties these rules to it is read from its source.
    [Theory]
    [InlineData("DictationOverlayWindow.xaml.cs", "_underNote.Cover(ShownStatus, () => ShowState(note))")]
    [InlineData("DictationOverlayWindow.xaml.cs", "_underNote.Forget();")]
    [InlineData("DictationOverlayWindow.xaml.cs", "_underNote.Take() is { } working")]
    [InlineData("DictationOverlayWindow.xaml.cs", "OverlayPillCatalog.NoticeAfterRedraw(")]
    [InlineData("DictationOverlayWindow.xaml.cs", "_recordingNotice = _isPreviewSession ? RecordingNoticeKind.None : _recordingNotice;")]
    [InlineData("App.DictationRuntime.cs", "window.ShowPassingNote(DictationStatus.Warning(")]
    [InlineData("App.ModelDelivery.Onboarding.cs", "DictationStatus.Quiet(pillSummary).BehindWhatIsOnThePill()")]
    [InlineData("App.Polish.cs", "OllamaHealthStatus(health.Health).BehindWhatIsOnThePill()")]
    [InlineData("MainWindow.xaml.cs", "status.LeavesThePill && _overlayWindow.IsActiveNonPreview")]
    [InlineData("Overlay/OverlayWin32Host.cs", "GetWindowLongPtr(_windowHandle, GwlExStyle) | WsExNoActivate")]
    [InlineData("Overlay/OverlayWin32Host.cs", "return MaNoActivate;")]
    public void TheAppAsksTheRule(string file, string call) =>
        Assert.Contains(call, File.ReadAllText(Path.Combine(AppFolder(), file)), StringComparison.Ordinal);

    private static string AppFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App");
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public void ALearnedCardRefusedDuringATakeIsShownWhenThePillFreesInTime(int secondsLater, bool inTime)
    {
        // #714: the card carries the only Undo for a word the app just learned.
        var waiting = new LearnedCardWaiting();
        var busy = true;
        var events = new List<string>();
        waiting.Offer(Guid.NewGuid(), () => !busy, () => events.Add("shown"), () => events.Add("dropped"), now: 0);
        Assert.Empty(events);

        busy = false;
        waiting.PillIsFree(secondsLater * 1000L);
        waiting.PillIsFree(secondsLater * 1000L);

        Assert.Equal([inTime ? "shown" : "dropped"], events);
    }

    [Fact]
    public void ANewerLearnedCardReplacesTheWaitingOneAndAWithdrawnOneNeverShows()
    {
        var waiting = new LearnedCardWaiting();
        var events = new List<string>();
        var newer = Guid.NewGuid();
        var busy = true;
        waiting.Offer(Guid.NewGuid(), () => !busy, () => events.Add("first shown"), () => events.Add("first dropped"), now: 0);
        waiting.Offer(newer, () => !busy, () => events.Add("second shown"), () => events.Add("second dropped"), now: 0);
        waiting.Withdraw(newer);
        busy = false;

        waiting.PillIsFree(0);

        Assert.Equal(["first dropped"], events);
    }

    [Fact]
    public void ALaterLineWaitsUnderAPassingNoteAndComesBackInPlaceOfTheOld()
    {
        var under = new PillUnderPassingNote();
        under.Cover(DictationStatus.Processing("warming"), () => { });

        under.Replace(DictationStatus.Processing("working").ReplacingOnly("warming"));

        Assert.Equal(DictationStatus.Processing("working"), under.Take());
    }

    /// <summary>The pill as the rule sees it: a status forgets what a note covered, as the window does.</summary>
    private sealed class Pill(DictationStatus first)
    {
        private readonly PillUnderPassingNote _under = new();

        public DictationStatus? Shown { get; private set; } = first;

        public void Show(DictationStatus status)
        {
            _under.Forget();
            Shown = status;
        }

        public void Note() => _under.Cover(Shown, () => Show(DictationStatus.Warning("busy")));

        public void NoteEnds() => Shown = _under.Take();

        public bool StillATakes => _under.IsCovering;
    }
}
