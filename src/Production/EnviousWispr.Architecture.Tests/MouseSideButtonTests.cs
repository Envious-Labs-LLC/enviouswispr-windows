using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A mouse side button as a recording shortcut. Ref: #835.</summary>
public sealed class MouseSideButtonTests
{
    private const uint Back = 0x05;
    private const uint Forward = 0x06;
    private const uint F8 = 0x77;

    [Theory]
    [InlineData("MouseBack", true)]
    [InlineData("mouseforward", true)]
    [InlineData("Ctrl+MouseBack", false)]
    public void ASideButtonIsARecordingShortcutAndAloneItLearnsTheFourGestures(string text, bool gestures)
    {
        var parsed = HotkeyGestureParser.Parse(text);

        Assert.True(parsed.Succeeded);
        Assert.Equal(gestures, HotkeyGestureParser.UnlocksGestures(parsed.Gesture!.Value));
        Assert.False(HotkeyGestureParser.ParseKeyed(text).Succeeded);
        Assert.False(HotkeyGestureParser.ParseOneShot(text).Succeeded);
    }

    [Theory]
    [InlineData("MouseLeft")]
    [InlineData("MouseRight")]
    [InlineData("MouseMiddle")]
    public void TheOtherMouseButtonsHaveNoName(string text) =>
        Assert.False(HotkeyGestureParser.Parse(text).Succeeded);

    [Fact]
    public void SettingsKeepASideButtonForRecordingAndRefuseItForCancelAndAddAWord()
    {
        static bool Accepted(Func<DictationPreferences, DictationPreferences> change) =>
            AppSettingsValidator.Validate(
                AppSettings.Default with
                {
                    Preferences = UserPreferences.Default with { Dictation = change(DictationPreferences.Default) },
                },
                AppErrorStage.SettingsSave) is null;

        Assert.True(Accepted(d => d with { PushToTalkGesture = "MouseBack" }));
        Assert.True(Accepted(d => d with { RecordUnpolishedGesture = "Ctrl+MouseForward" }));
        Assert.False(Accepted(d => d with { CancelGesture = "MouseBack" }));
        Assert.False(Accepted(d => d with { QuickAddGesture = "MouseForward" }));
    }

    [Theory]
    [InlineData("MouseBack", "Mouse Back")]
    [InlineData("Ctrl+MouseForward", "Ctrl+Mouse Forward")]
    [InlineData("RightCtrl", "RightCtrl")]
    public void ASentenceNamesTheButtonInWordsAndLeavesKeysAlone(string saved, string shown) =>
        Assert.Equal(shown, HotkeyGestureText.Readable(saved));

    [Fact]
    public void RecordingAShortcutTakesASideButtonWhenItComesUp()
    {
        var capture = new KeybindCaptureStateMachine(allowModifierOnly: true, allowEscapeAsBinding: false);

        Assert.Equal(KeybindCaptureStatus.Listening, capture.Process(Forward, isKeyDown: true).Status);
        var result = capture.Process(Forward, isKeyDown: false);

        Assert.Equal(KeybindCaptureStatus.Committed, result.Status);
        Assert.Equal("MouseForward", result.GestureText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModifierHeldAsTheButtonWentDownIsPartOfIt(bool modifierLetGoFirst)
    {
        var capture = new KeybindCaptureStateMachine(allowModifierOnly: true, allowEscapeAsBinding: false);
        capture.Process(0xA2, isKeyDown: true);
        capture.Process(Back, isKeyDown: true);
        if (modifierLetGoFirst)
        {
            Assert.Equal(KeybindCaptureStatus.Listening, capture.Process(0xA2, isKeyDown: false).Status);
        }

        Assert.Equal("Ctrl+MouseBack", capture.Process(Back, isKeyDown: false).GestureText);
    }

    [Theory]
    [InlineData(false, 0x05u, "A mouse button works only for the recording shortcuts.")]
    [InlineData(true, 0x02u, "Only the side buttons of a mouse can be used.")]
    [InlineData(true, 0x04u, "Only the side buttons of a mouse can be used.")]
    public void AButtonThatCannotBeUsedSaysWhy(bool recordingSlot, uint button, string hint)
    {
        var capture = new KeybindCaptureStateMachine(recordingSlot, allowEscapeAsBinding: false);

        var down = capture.Process(button, isKeyDown: true);

        Assert.Equal(KeybindCaptureStatus.InvalidAttempt, down.Status);
        Assert.StartsWith(hint, down.HintMessage, StringComparison.Ordinal);
        Assert.Equal(KeybindCaptureStatus.Listening, capture.Process(button, isKeyDown: false).Status);
    }

    [Fact]
    public void HoldingTheButtonRecordsAndLettingItGoStopsAndBothAreTaken()
    {
        var clock = new Clock();
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.None), clock);

        var down = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);
        tracker.SetRecordingActive(true);
        clock.Advance(1000);
        tracker.TickDecision();
        var up = tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None);

        Assert.Equal((true, PushToTalkSignal.Pressed), (down.Consume, down.Signal));
        Assert.Equal(PushToTalkSignal.Released, up.Signal);
    }

    [Fact]
    public void TwoQuickPressesRecordHandsFreeAndOneMoreStops()
    {
        var clock = new Clock();
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.None), clock);

        Assert.True(Tap(tracker, clock));
        tracker.SetRecordingActive(true);
        var second = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);
        Assert.Equal((true, PushToTalkSignal.Pressed, true), (second.Consume, second.Signal, second.IsHandsFree));
        clock.Advance(50);
        Assert.Null(tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None).Signal);
        clock.Advance(400);
        Assert.Null(tracker.TickDecision());

        clock.Advance(1000);
        Assert.True(Tap(tracker, clock));
        clock.Advance(400);
        Assert.Equal(PushToTalkSignal.Released, tracker.TickDecision()?.Signal);
    }

    [Fact]
    public void APressWithKeysNothingAsksForGoesToTheProgram()
    {
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.None), new Clock());

        var down = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.Control);
        var unbound = tracker.ProcessSideButton(Forward, isKeyDown: true, HotkeyModifiers.None);

        Assert.Equal((false, (PushToTalkSignal?)null), (down.Consume, down.Signal));
        Assert.False(unbound.Consume);
    }

    [Fact]
    public void WithAModifierItRecordsOnlyWithThatModifier()
    {
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.Control), new Clock());

        Assert.False(tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None).Consume);
        var down = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.Control);
        tracker.SetRecordingActive(true);
        var up = tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None);

        Assert.Equal((true, PushToTalkSignal.Pressed), (down.Consume, down.Signal));
        Assert.Equal(PushToTalkSignal.Released, up.Signal);
    }

    /// <summary>A permission prompt in the middle of a hold takes the release; the next press must end the take.</summary>
    [Theory]
    [InlineData(HotkeyModifiers.None)]
    [InlineData(HotkeyModifiers.Control)]
    public void APressAfterALostReleaseEndsTheRecordingAndStartsNoOther(HotkeyModifiers modifiers)
    {
        var clock = new Clock();
        var tracker = Bound(new HotkeyBinding(Back, modifiers), clock);
        tracker.ProcessSideButton(Back, isKeyDown: true, modifiers);
        tracker.SetRecordingActive(true);
        clock.Advance(3000);
        tracker.TickDecision();

        var next = tracker.ProcessSideButton(Back, isKeyDown: true, modifiers);
        tracker.SetRecordingActive(false);
        var release = tracker.ProcessSideButton(Back, isKeyDown: false, modifiers);
        clock.Advance(1000);

        Assert.Equal((true, PushToTalkSignal.Released), (next.Consume, next.Signal));
        Assert.Null(release.Signal);
        Assert.Null(tracker.TickDecision()?.Signal);
    }

    /// <summary>Windows never records a button this app took, so the reconcile must not ask it and let go.</summary>
    [Fact]
    public void TheKeyboardStateNeverLetsGoOfAHeldButton()
    {
        var clock = new Clock();
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.None), clock);
        tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);
        tracker.SetRecordingActive(true);
        clock.Advance(1000);
        tracker.TickDecision();

        tracker.ReconcileHeldKeys(_ => false);

        Assert.True(tracker.HasHeldState);
        Assert.Equal(PushToTalkSignal.Released, tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None).Signal);
    }

    [Fact]
    public void WindowsIsNeverAskedWhetherAnotherProgramHoldsAButton()
    {
        var asked = 0;

        var conflict = WindowsPushToTalkHook.ProbeRecordKey(
            HotkeyGestureParser.Parse("MouseBack").Gesture!.Value,
            Back,
            (_, _) =>
            {
                asked++;
                return null;
            });

        Assert.Null(conflict);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void AShortcutOfKeysPutsNoHookOnTheMouseAndAButtonsGoesAwayWithIt()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        var preferences = DictationPreferences.Default;
        uint[] keys = [.. new[] { preferences.PushToTalkGesture, preferences.RecordUnpolishedGesture, preferences.RecordTranslateGesture }
            .Select(text => HotkeyGestureParser.ParseOptional(text).Gesture)
            .Select(gesture => gesture is { } bound && WindowsPushToTalkHook.TryMapRecordKey(bound, out var key) ? key : 0u)];

        var byDefault = WindowsPushToTalkHook.ListenForSideButtons(() => owner, static (_, _) => true, keys);

        Assert.False(byDefault.Needed);
        Assert.Equal(0, driver.Installs);

        var chosen = WindowsPushToTalkHook.ListenForSideButtons(() => owner, static (_, _) => true, [Back]);
        Assert.Equal(1, driver.Installs);
        Assert.True(owner.IsInstalled);

        chosen.Listener!.Dispose();
        Assert.False(owner.IsInstalled);
        Assert.Equal(1, driver.Uninstalls);
    }

    [Fact]
    public void ATakenButtonKeepsItsReleaseAfterTheShortcutThatTookItIsGone()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        var edges = new List<bool>();
        var listener = owner.Listen(SideButtonPriority.Recording, (_, down) =>
        {
            edges.Add(down);
            return true;
        })!;

        Assert.True(driver.Press(Back));
        listener.Dispose();

        Assert.True(owner.IsInstalled);
        Assert.True(driver.Release(Back));
        Assert.Equal([true], edges);
        Assert.False(owner.IsInstalled);
    }

    [Fact]
    public void AReleaseWhosePressWasNotTakenGoesToTheProgram()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        using var listener = owner.Listen(SideButtonPriority.Recording, static (_, _) => false);

        Assert.False(driver.Press(Forward));
        Assert.False(driver.Release(Forward));
    }

    [Theory]
    [InlineData(true, new[] { "recording" })]
    [InlineData(false, new[] { "recording", "capture" })]
    public void TheRecordingShortcutIsAskedBeforeAShortcutBeingRecorded(bool takeGoingOn, string[] asked)
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        var offered = new List<string>();
        using var capture = owner.Listen(SideButtonPriority.Capture, (_, _) => Offer("capture", true));
        using var recording = owner.Listen(SideButtonPriority.Recording, (_, _) => Offer("recording", takeGoingOn));

        Assert.True(driver.Press(Back));

        Assert.Equal(asked, offered);

        bool Offer(string name, bool take)
        {
            offered.Add(name);
            return take;
        }
    }

    /// <summary>A hands-free take started with the button ends with it, even while a shortcut field is waiting.</summary>
    [Fact]
    public void WhileAShortcutIsBeingRecordedTheButtonStillEndsTheTakeItStarted()
    {
        var clock = new Clock();
        var tracker = Bound(new HotkeyBinding(Back, HotkeyModifiers.None), clock);
        Tap(tracker, clock);
        tracker.SetRecordingActive(true);
        Tap(tracker, clock);
        clock.Advance(400);
        tracker.TickDecision();

        tracker.SetCapturingKeybind(true);
        clock.Advance(1000);
        var during = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);
        tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None);
        clock.Advance(400);
        var stop = tracker.TickDecision();
        tracker.SetRecordingActive(false);
        clock.Advance(1000);
        tracker.TickDecision();
        var after = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);

        Assert.True(during.Consume);
        Assert.Equal(PushToTalkSignal.Released, stop?.Signal);
        Assert.False(after.Consume);
    }

    [Fact]
    public void ALockedScreenForgetsAHeldButton()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        using var listener = owner.Listen(SideButtonPriority.Recording, static (_, _) => true);
        driver.Press(Back);

        owner.ForgetHeldButtons();

        Assert.False(driver.Release(Back));
    }

    [Fact]
    public void ASilentHookIsPutInAgainLessAndLessOftenAndSaidOnce()
    {
        var clock = new Clock();
        var driver = new FakeDriver();
        var owner = Owner(driver, clock);
        var said = 0;
        owner.WentQuiet += () => said++;
        using var listener = owner.Listen(SideButtonPriority.Recording, static (_, _) => true);

        // The pointer moves at every beat and the hook sees nothing of it.
        for (var beat = 0; beat < 30; beat++)
        {
            clock.Advance(2000);
            driver.Pointer = (beat + 1, 0);
            owner.Beat();
        }

        // 2, 4, 8, 16 and 32 seconds apart within the minute: five, where one every beat would be thirty.
        Assert.Equal(5, driver.Reinstalls);
        Assert.Equal(1, said);

        driver.Move();
        owner.Beat();
        clock.Advance(2000);
        driver.Pointer = (99, 0);
        owner.Beat();

        Assert.Equal(6, driver.Reinstalls);
        Assert.Equal(2, said);
    }

    [Fact]
    public void APointerAtRestLeavesTheHookAlone()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        using var listener = owner.Listen(SideButtonPriority.Recording, static (_, _) => true);

        owner.Beat();
        owner.Beat();

        Assert.Equal(0, driver.Reinstalls);
    }

    /// <summary>A hook Windows dropped never hears the release, so a held button must not stop it being put back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PuttingTheHookInAgainWithAButtonDownStillTakesTheRelease(bool afterResume)
    {
        var clock = new Clock();
        var driver = new FakeDriver();
        var owner = Owner(driver, clock);
        using var listener = owner.Listen(SideButtonPriority.Recording, static (_, _) => true);
        driver.Press(Back);
        owner.Beat();

        if (afterResume)
        {
            owner.Reinstall();
        }
        else
        {
            clock.Advance(2000);
            driver.Pointer = (5, 5);
            owner.Beat();
        }

        Assert.Equal(1, driver.Reinstalls);
        Assert.True(driver.Release(Back));
    }

    [Fact]
    public void ALostReleaseLeavesTheButtonWorking()
    {
        var driver = new FakeDriver();
        var owner = Owner(driver);
        var presses = 0;
        using var listener = owner.Listen(SideButtonPriority.Recording, (_, down) =>
        {
            presses += down ? 1 : 0;
            return true;
        });
        driver.Press(Back);

        Assert.True(driver.Press(Back));
        Assert.True(driver.Release(Back));
        Assert.False(driver.Release(Back));
        Assert.Equal(2, presses);
    }

    private static WindowsSideButtonHook Owner(FakeDriver driver, Clock? clock = null)
    {
        clock ??= new Clock();
        return new WindowsSideButtonHook(driver, () => clock.Now, static action => action());
    }

    private static HotkeyEdgeTracker Bound(HotkeyBinding record, Clock clock) =>
        new(
            record,
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk,
            recordUnpolished: new HotkeyBinding(F8, HotkeyModifiers.None),
            clock: () => clock.Now);

    private static bool Tap(HotkeyEdgeTracker tracker, Clock clock)
    {
        var down = tracker.ProcessSideButton(Back, isKeyDown: true, HotkeyModifiers.None);
        clock.Advance(50);
        tracker.ProcessSideButton(Back, isKeyDown: false, HotkeyModifiers.None);
        clock.Advance(50);
        return down.Consume;
    }

    private sealed class Clock
    {
        public TimeSpan Now { get; private set; } = TimeSpan.FromSeconds(10);

        public void Advance(int milliseconds) => Now += TimeSpan.FromMilliseconds(milliseconds);
    }

    private sealed class FakeDriver : ISideButtonDriver
    {
        private Func<int, uint, bool>? _onEvent;

        public int Installs { get; private set; }

        public int Uninstalls { get; private set; }

        public int Reinstalls { get; private set; }

        public (int X, int Y)? Pointer { get; set; } = (0, 0);

        public bool Install(Func<int, uint, bool> onEvent)
        {
            _onEvent = onEvent;
            Installs++;
            return true;
        }

        public void Reinstall() => Reinstalls++;

        public void Uninstall()
        {
            _onEvent = null;
            Uninstalls++;
        }

        public (int X, int Y)? PointerPosition() => Pointer;

        public bool Press(uint button) => Send(WindowsSideButtonHook.WmXButtonDown, button);

        public bool Release(uint button) => Send(WindowsSideButtonHook.WmXButtonUp, button);

        public void Move() => _onEvent?.Invoke(WindowsSideButtonHook.WmMouseMove, 0);

        private bool Send(int message, uint button) =>
            _onEvent?.Invoke(message, (button == Back ? 1u : 2u) << 16) ?? false;
    }
}
