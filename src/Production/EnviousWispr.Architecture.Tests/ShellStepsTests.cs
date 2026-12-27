using EnviousWispr.App.Composition;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a key and the saved settings mean for a take, and the shell lines that connect the rest. Ref: #759.</summary>
public sealed class ShellStepsTests
{
    private static readonly UserPreferences Saved = UserPreferences.Default with
    {
        CopyInsteadOfPaste = true,
        PasteTargetMode = PasteTargetMode.WhereCursorIsAtRelease,
        SmartInsertionEnabled = false,
        ExcludeDictationsFromClipboardHistory = false,
        RemoteDesktopPasteMode = RemoteDesktopPasteMode.SendCtrlV,
    };

    [Theory]
    [InlineData(PushToTalkSignal.Pressed, DictationRecordRole.RecordUnpolished, DictationPolishIntent.SkipPolish)]
    [InlineData(PushToTalkSignal.Pressed, DictationRecordRole.RecordTranslate, DictationPolishIntent.Translate)]
    [InlineData(PushToTalkSignal.Pressed, DictationRecordRole.Primary, DictationPolishIntent.Configured)]
    [InlineData(PushToTalkSignal.Released, DictationRecordRole.RecordUnpolished, DictationPolishIntent.Configured)]
    public void TheKeyThatStartsATakeDecidesItsPolish(PushToTalkSignal signal, DictationRecordRole role, DictationPolishIntent expected) =>
        Assert.Equal(expected, SessionSettings.PolishIntent(signal, role));

    [Fact]
    public async Task ATakeCarriesTheDeliverySettingsSavedByThenAndRecordsFromTheChosenMicrophone()
    {
        var current = UserPreferences.Default;
        var capture = new FakeAudioCapture();
        await using var controller = SessionSettings.CreateController(
            capture,
            new FakeTargetProvider(101),
            TimeSpan.Zero,
            () => current,
            _ => Task.FromResult<AudioDeviceId?>(new AudioDeviceId("chosen")));

        current = Saved;
        var options = controller.CaptureStartContext().DeliveryOptions;
        await controller.PressAsync();

        Assert.Equal(
            TextDeliveryOptions.Default with
            {
                CopyInsteadOfPaste = true,
                TargetMode = PasteTargetMode.WhereCursorIsAtRelease,
                SmartInsertionEnabled = false,
                ExcludeFromClipboardHistory = false,
                RemoteDesktopPasteMode = RemoteDesktopPasteMode.SendCtrlV,
            },
            options);
        Assert.Equal(new AudioDeviceId("chosen"), capture.StartedOn);
    }

    [Fact]
    public void AnEarlierDictationIsDeliveredAgainUnderTheSavedSettings() =>
        Assert.Equal(
            TextDeliveryOptions.Default with
            {
                SmartInsertionEnabled = false,
                ExcludeFromClipboardHistory = false,
                RemoteDesktopPasteMode = RemoteDesktopPasteMode.SendCtrlV,
            },
            SessionSettings.ReuseDeliveryOptions(Saved));

    [Fact]
    public async Task QuittingFinishesTheTakeInFlightIntoHistory()
    {
        var world = ComposedSessionWorld.Create("words");
        await world.PressAsync();

        ExitSteps.CloseAdmission(world.Persistence, world.Coordinator);
        await ExitSteps.PreserveInFlightDictationAsync(
            world.Coordinator, _ => Task.CompletedTask, world.Persistence, TimeSpan.FromSeconds(5));

        Assert.True(world.Persistence.IsExitPreservationActive, "A take cut off by quitting is no longer kept for the next start.");
        Assert.True(world.HistoryStore.Added.Count == 1, "Quitting during a dictation loses it.");
    }

    // THE LINES THAT STAY IN THE SHELL, which no test compiles. Each is read as code, so a commented-out line fails.
    [Theory]
    [InlineData("App.xaml.cs", "App", "wasapi.AttachRecoverySpoolSink",
        "after a crash there is no recording: the recorder is not connected to the recovery store")]
    [InlineData("App.xaml.cs", "CompleteStartupCoreAsync", "StartStartupRecoveryReplay();",
        "a recording kept after a crash is never read")]
    [InlineData("App.xaml.cs", "OnSettingsChanged", "_observabilityService?.ApplySettings(settings,",
        "turning off usage counts changes nothing until a restart")]
    [InlineData("App.Transcription.cs", "ConfigureTranscriptionCoreAsync", "_transcriptionEngine.WithCpuFallbackFactory(",
        "after a graphics card fault the processor does not take over the dictation")]
    [InlineData("App.Transcription.cs", "ConfigureTranscriptionCoreAsync",
        "await_transcriptionEngine.DisposeAsync().ConfigureAwait(true);_transcriptionEngine=CreateCpuEngine(engine,",
        "a graphics card that does not start leaves no speech at all")]
    [InlineData("App.DictationRuntime.cs", "OnPushToTalkSignalled", "polishIntent,args.HoldDurationOffset);",
        "the no-polish and translate keys polish the dictation the ordinary way")]
    [InlineData("App.DictationRuntime.cs", "ConfigurePushToTalk", "()=>_settings.Preferences,ResolveCaptureAudioDeviceAsync);",
        "a dictation ignores the saved delivery settings and the chosen microphone")]
    [InlineData("App.DictationRuntime.cs", "ConfigurePushToTalk",
        "()=>SessionSettings.ReuseDeliveryOptions(_settings.Preferences)," +
        "(window,cancellation)=>WindowsForegroundTargetProvider.ReacquireAsync(window,TimeSpan.FromMilliseconds(1000),cancellation),ProtectedWords:",
        "the paste-last shortcut ignores the saved delivery settings")]
    [InlineData("App.DictationRuntime.cs", "ConfigurePushToTalk",
        "()=>SessionSettings.ReuseDeliveryOptions(_settings.Preferences)," +
        "(window,cancellation)=>WindowsForegroundTargetProvider.ReacquireAsync(window,TimeSpan.FromMilliseconds(1000),cancellation),_sessionPersistence,",
        "pasting a saved dictation ignores the saved delivery settings")]
    [InlineData("App.DictationRuntime.cs", "ResolveCaptureAudioDeviceAsync", "varpreferredId=_settings.PreferredMicrophoneId;",
        "the chosen microphone is ignored")]
    [InlineData("App.DictationRuntime.cs", "ConfigurePushToTalk", "CancelArmed:armed=>_pushToTalkHook?.SetCancelArmed(armed)",
        "Escape no longer cancels a dictation while it is transcribing")]
    [InlineData("App.DictationRuntime.cs", "ConfigurePushToTalk", "_pushToTalkHook.Signalled+=OnPushToTalkSignalled;",
        "the recording shortcut does nothing")]
    [InlineData("App.TrayAndLifecycle.cs", "LifetimeParts", "ExitSteps.CloseAdmission(_sessionPersistence,_sessionCoordinator);",
        "quitting during a dictation loses it")]
    [InlineData("App.TrayAndLifecycle.cs", "LifetimeParts", "PreserveInFlightDictation:PreserveInFlightDictationOnExitAsync",
        "quitting no longer waits for the dictation in flight")]
    [InlineData("App.TrayAndLifecycle.cs", "PreserveInFlightDictationOnExitAsync", "awaitExitSteps.PreserveInFlightDictationAsync(_sessionCoordinator,",
        "quitting no longer waits for the dictation in flight")]
    [InlineData("App.UserData.cs", "DeleteAllDataAndLeaveAsync",
        "Volatile.Write(ref_dataDeletion,DeletionPending);_exitRequested=true;awaitPrepareForExitAsync()",
        "Delete all EnviousWispr data removes the keys and leaves the words on the disk")]
    public void TheShellStillConnects(string file, string member, string code, string whatAPersonWouldMeet) =>
        Assert.True(
            CodeOf(file, member).Contains(code, StringComparison.Ordinal),
            $"{file} {member} lost `{code}`: {whatAPersonWouldMeet}.");

    /// <summary>A shell method or constructor (every overload) as its tokens run together: no comments, no spacing.</summary>
    private static string CodeOf(string file, string member)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent!;
        }

        var source = File.ReadAllText(Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App", file));
        return string.Concat(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .Where(node => member == (node switch
            {
                MethodDeclarationSyntax method => method.Identifier.Text,
                ConstructorDeclarationSyntax constructor => constructor.Identifier.Text,
                _ => null,
            }))
            .SelectMany(node => node.DescendantTokens())
            .Select(token => token.Text));
    }
}
