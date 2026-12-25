using System.Text.Json;
using System.Windows.Forms;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Input;
using static EnviousWispr.Services.Input.WindowsClipboardPaste;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A paste keystroke Windows did not take: what is tried again, what never is, and what is written (#499).</summary>
/// <remarks>Every test counts key-down sends: one too many is a second paste of the same words.</remarks>
[Collection("SystemClipboard")]
public sealed class PasteRefusalRetryTests
{
    private const int AccessDenied = 5;

    [Fact]
    public void KeyDownThatPutInNothingIsReportedAndNotReleased()
    {
        var keys = new Keyboard(down: _ => new KeyEvents(false, 0, AccessDenied));

        var send = keys.Chord();

        Assert.Equal(PasteSendFailure.KeyDownNothingSent, send.Failure);
        Assert.Equal(AccessDenied, send.Win32Error);
        Assert.Equal(["down"], keys.Sends);
    }

    [Fact]
    public void PartlySentKeyDownIsReleased()
    {
        var keys = new Keyboard(down: _ => new KeyEvents(false, 1, AccessDenied));

        var send = keys.Chord();

        Assert.Equal(PasteSendFailure.KeyDownPartlySent, send.Failure);
        Assert.Equal(1, send.Inserted);
        Assert.Equal(["down", "up"], keys.Sends);
    }

    [Fact]
    public void FailedKeyUpKeepsItsOwnErrorAndIsReleasedAgain()
    {
        var keys = new Keyboard(up: attempt => attempt == 1 ? new KeyEvents(false, 0, AccessDenied) : true);

        var send = keys.Chord();

        Assert.Equal(PasteSendFailure.KeyUpFailed, send.Failure);
        Assert.Equal(AccessDenied, send.Win32Error);
        Assert.Equal(["down", "up", "up"], keys.Sends);
    }

    [ClipboardFact]
    public async Task OrdinaryPasteReadsNoDesktopAndCarriesNothing()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard();

        var result = await Paste(keys, readDesktop: () => throw new InvalidOperationException("read on a good paste"));

        Assert.True(result.Delivered);
        Assert.Null(result.PasteKeys);
        Assert.Equal(1, keys.Downs);
    }

    [ClipboardFact]
    public async Task RetryThatWorksPastesOnceAndKeepsTheFirstFailure()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: attempt => attempt == 1 ? new KeyEvents(false, 0, AccessDenied) : true);
        var waits = new List<double>();

        var result = await Paste(keys, wait: delay => waits.Add(delay.TotalMilliseconds));

        Assert.True(result.Delivered);
        Assert.Equal(2, keys.Downs);
        Assert.Equal(1, keys.Ups);
        Assert.Equal([50d], waits);
        Assert.Equal(
            new PasteKeyDiagnostic(PasteSendFailure.KeyDownNothingSent, 0, AccessDenied, PasteDesktopKind.Other, 2),
            result.PasteKeys);
    }

    [ClipboardFact]
    public async Task TriesStopAfterFourAndTheWordsStayOnTheClipboard()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 0, AccessDenied));
        var waits = new List<double>();

        var result = await Paste(keys, wait: delay => waits.Add(delay.TotalMilliseconds));

        Assert.False(result.Delivered);
        Assert.True(result.ClipboardFallback);
        Assert.Equal(TextDeliveryRefusalReason.InputBlocked, result.RefusalReason);
        Assert.Equal(4, keys.Downs);
        Assert.Equal([50d, 150d, 300d], waits);
        Assert.Equal(4, result.PasteKeys?.Tries);
        Assert.Equal("kept words ", OnSta(Clipboard.GetText));
    }

    [ClipboardFact]
    public async Task PartlySentKeyDownIsNeverTriedAgain()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 1, AccessDenied));

        var result = await Paste(keys, wait: _ => Assert.Fail("waited to try a partly sent chord again"));

        Assert.False(result.Delivered);
        Assert.Equal(1, keys.Downs);
        Assert.Equal(PasteSendFailure.KeyDownPartlySent, result.PasteKeys?.Failure);
    }

    [ClipboardFact]
    public async Task FailedKeyUpIsNeverTriedAgain()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(up: attempt => attempt == 1 ? false : true);

        var result = await Paste(keys, wait: _ => Assert.Fail("waited to paste again after the key-down went in"));

        Assert.False(result.Delivered);
        Assert.Equal(1, keys.Downs);
        Assert.Equal(PasteSendFailure.KeyUpFailed, result.PasteKeys?.Failure);
    }

    [ClipboardFact]
    public async Task CancelDuringAWaitEndsTheTries()
    {
        using var clipboard = SavedClipboard.Capture();
        using var cancel = new CancellationTokenSource();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 0, AccessDenied));
        var waits = 0;

        var result = await Paste(
            keys,
            wait: _ =>
            {
                waits++;
                cancel.Cancel();
            },
            cancellationToken: cancel.Token);

        Assert.False(result.Delivered);
        Assert.Equal(1, keys.Downs);
        Assert.Equal(1, waits);
    }

    [ClipboardFact]
    public async Task SomebodyElsesCopyDuringAWaitIsLeftAloneAndNothingMoreIsSent()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 0, AccessDenied));

        var result = await Paste(keys, wait: _ => SetClipboardTextOrThrow("their newer copy"));

        Assert.False(result.Delivered);
        Assert.False(result.ClipboardFallback);
        Assert.Equal(TextDeliveryRoute.None, result.Route);
        Assert.Equal(TextDeliveryRefusalReason.InputBlocked, result.RefusalReason);
        Assert.True(result.PasteStopped);
        Assert.Equal(1, keys.Downs);
        Assert.Equal("their newer copy", OnSta(Clipboard.GetText));
    }

    [ClipboardFact]
    public async Task ACopyThatBeatsTheFallbackRewriteIsNeverReportedAsTheWords()
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 1, AccessDenied));

        // Another thread copies while the rewrite waits for the clipboard, and the rewrite gives up as the real one does.
        var result = await Paste(keys, writeFallback: (_, _, _) =>
        {
            var other = new Thread(() => Clipboard.SetText("their newer copy"));
            other.SetApartmentState(ApartmentState.STA);
            other.Start();
            other.Join();
            throw new ThreadStateException("the clipboard is held");
        });

        Assert.False(result.ClipboardFallback);
        Assert.True(result.PasteStopped);
        Assert.Equal("their newer copy", OnSta(Clipboard.GetText));
    }

    [ClipboardFact]
    public async Task ACopyMadeJustBeforeTheRefusedKeysRewriteIsNeverWrittenOver()
    {
        // #555: the clipboard still looks like ours when the rewrite is decided, and their copy lands before it writes.
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 1, AccessDenied));

        var result = await Paste(keys, writeFallback: (window, text, expected) =>
        {
            var other = new Thread(() => Clipboard.SetText("their newer copy"));
            other.SetApartmentState(ApartmentState.STA);
            other.Start();
            other.Join();
            return UnmarkedClipboardWriter(window, text, expected);
        });

        Assert.False(result.ClipboardFallback);
        Assert.True(result.PasteStopped);
        Assert.Equal("their newer copy", OnSta(Clipboard.GetText));
    }

    [ClipboardFact]
    public async Task ARewriteReplacedAsSoonAsItWasMadeIsNeverReportedAsCopied()
    {
        // #555: the rewrite succeeded and somebody replaced it before it could be claimed.
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 1, AccessDenied));

        var result = await Paste(keys, writeFallback: (window, text, expected) =>
        {
            var written = UnmarkedClipboardWriter(window, text, expected);
            var other = new Thread(() => Clipboard.SetText("their newer copy"));
            other.SetApartmentState(ApartmentState.STA);
            other.Start();
            other.Join();
            return written with { OwnedSequence = null };
        });

        Assert.False(result.ClipboardFallback);
        Assert.True(result.PasteStopped);
        Assert.Equal("their newer copy", OnSta(Clipboard.GetText));
    }

    [ClipboardTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreflightThatNoLongerPassesEndsTheTries(bool throws)
    {
        using var clipboard = SavedClipboard.Capture();
        var keys = new Keyboard(down: _ => new KeyEvents(false, 0, AccessDenied));
        var asked = 0;

        var result = await Paste(keys, preflight: () => ++asked == 1
            ? TextDeliveryRefusalReason.None
            : throws
                ? throw new InvalidOperationException("target gone")
                : TextDeliveryRefusalReason.TargetChanged);

        Assert.False(result.Delivered);
        Assert.True(result.ClipboardFallback);
        Assert.Equal(TextDeliveryRefusalReason.InputBlocked, result.RefusalReason);
        Assert.Equal(1, keys.Downs);
    }

    [Fact]
    public void OnlyAStoppedPasteHasItsOwnLineAndOtherBlockedPastesKeepTheirs()
    {
        var blocked = new DeliveryResult(
            DictationSessionId.Create(),
            Delivered: false,
            ClipboardFallback: false,
            RefusalReason: TextDeliveryRefusalReason.InputBlocked);

        Assert.Equal(
            DictationStatus.Warning("Paste stopped. Text is held safely in memory"),
            DeliveryStatusReport.For(blocked with { PasteStopped = true }));
        Assert.Equal(DictationStatus.Error("Text delivery stopped safely"), DeliveryStatusReport.For(blocked));
        Assert.Equal(
            DictationStatus.Warning("Copied. Press Ctrl+V"),
            DeliveryStatusReport.For(blocked with { ClipboardFallback = true }));
    }

    [Fact]
    public async Task AQuitOrInterruptionEndsAWaitAtOnce()
    {
        using var cancel = new CancellationTokenSource();
        var waiting = RunOnStaForTestingAsync(() => WaitUnlessCancelled(TimeSpan.FromMinutes(10), cancel.Token));

        cancel.Cancel();

        // True means the cancel ended it; a wait that ran its course answers false.
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void TheDiagnosticReachesTheLocalLineAndIsDroppedWholeWhenOutOfBounds()
    {
        var keys = new PasteKeyDiagnostic(PasteSendFailure.KeyDownNothingSent, 0, AccessDenied, PasteDesktopKind.CouldNotOpen, 4);
        var line = LocalDiagnosticLine.From(
            PrivacySafeDiagnosticRecord.From(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.TextDeliveryRefused, PasteKeys: keys)),
            Guid.NewGuid());

        var written = JsonSerializer.Serialize(line, JsonLineFileLogger.SerializerOptions);

        Assert.True(JsonLineFileLogger.TryParseRecord(written, out var read));
        Assert.Equal(keys, read!.PasteKeys);
        Assert.False(JsonLineFileLogger.TryParseRecord(written.Replace("\"tries\":4", "\"tries\":9", StringComparison.Ordinal), out _));
        Assert.Null(PrivacySafeDiagnosticRecord.From(
            new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.TextDeliveryRefused, PasteKeys: keys with { Tries = 9 })).PasteKeys);
    }

    private static Task<TextCommitResult> Paste(
        Keyboard keys,
        Func<TextDeliveryRefusalReason>? preflight = null,
        Func<PasteDesktopKind>? readDesktop = null,
        Action<TimeSpan>? wait = null,
        ClipboardTextWriter? writeFallback = null,
        CancellationToken cancellationToken = default) =>
        PasteAsync(
            "kept words",
            "kept words ",
            restoreClipboard: true,
            preflight ?? (static () => TextDeliveryRefusalReason.None),
            UnmarkedClipboardWriter,
            keys.Chord,
            cancellationToken,
            settleDelay: TimeSpan.Zero,
            // A second writer, as production has: a refused paste rewrites the words with it for a manual Ctrl+V.
            writeFallbackText: writeFallback ?? (static (window, text, expected) => UnmarkedClipboardWriter(window, text, expected)),
            readDesktop: readDesktop ?? (static () => PasteDesktopKind.Other),
            retryWait: wait ?? (static _ => { }));

    private static T OnSta<T>(Func<T> action) => RunOnStaForTestingAsync(action).GetAwaiter().GetResult();

    /// <summary>The production chord over a stand-in SendInput: each answer is told which key-down or key-up this is.</summary>
    private sealed class Keyboard(Func<int, KeyEvents>? down = null, Func<int, KeyEvents>? up = null)
    {
        public List<string> Sends { get; } = [];

        public int Downs => Sends.Count(send => send == "down");

        public int Ups => Sends.Count(send => send == "up");

        public PasteKeySend Chord() => SendHoldAndReleaseChord(
            BuildCtrlVInputs(),
            TimeSpan.Zero,
            inputs =>
            {
                var isUp = (inputs[0].Union.Keyboard.Flags & 0x0002u) != 0;
                Sends.Add(isUp ? "up" : "down");
                return (isUp ? up?.Invoke(Ups) : down?.Invoke(Downs)) ?? true;
            },
            static _ => { });
    }

    private sealed class SavedClipboard(ClipboardSnapshot snapshot) : IDisposable
    {
        public static SavedClipboard Capture()
        {
            var snapshot = OnSta(() => TrySnapshotClipboard());
            Assert.NotNull(snapshot);
            return new SavedClipboard(snapshot!);
        }

        public void Dispose() => _ = OnSta(() => TryRestoreClipboard(snapshot));
    }
}
