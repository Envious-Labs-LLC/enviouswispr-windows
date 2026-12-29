using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

public sealed class PowerShortcutsAndTranslationTests
{
    private const uint RightControl = 0xA3;
    private const uint LeftControl = 0xA2;
    private const uint LeftAlt = 0xA4;
    private const uint LeftShift = 0xA0;
    private const uint RightShift = 0xA1;
    private const uint LeftWindows = 0x5B;
    private const uint Space = 0x20;
    private const uint LetterC = 0x43;
    private const uint F8 = 0x77;
    private const uint F9 = 0x78;
    private const uint F10 = 0x79;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    // ---- #3517: Hold Record Key + Press Space to Lock Hands-Free ----

    [Fact]
    public void SpaceLockPromotesHeldModifierToHandsFreeEnforcesCooldownAndSkipsTripleCancel()
    {
        var policy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);

        Assert.Equal(HotkeyGestureOutcome.HoldStarted, policy.Process(RightControl, isKeyDown: true, Ms(0)));
        Assert.True(policy.IsHolding);
        Assert.False(policy.IsRecordingHandsFree);

        Assert.True(policy.TryLockWhileHeld(Ms(60)));
        Assert.True(policy.IsRecordingHandsFree);
        Assert.True(policy.IsLockedWhileHeld);
        Assert.False(policy.IsHolding);

        // Releasing the original held modifier must keep hands-free running.
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, Ms(140)));
        Assert.True(policy.IsRecordingHandsFree);

        // Tapping within 500ms lock cooldown must NOT stop the locked recording.
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, Ms(300)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, Ms(340)));
        Assert.True(policy.IsRecordingHandsFree);

        // Three quick taps after cooldown stop cleanly rather than triple-press cancelling.
        foreach (var tapAt in new[] { 650, 720, 790 })
        {
            Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, Ms(tapAt)));
            Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, Ms(tapAt + 30)));
        }

        var deadline = policy.NextDeadline;
        Assert.NotNull(deadline);
        Assert.Equal(HotkeyGestureOutcome.ToggleStopped, policy.Elapsed(deadline!.Value + Ms(1)));
        Assert.False(policy.IsRecordingHandsFree);
        Assert.False(policy.IsLockedWhileHeld);
    }

    [Fact]
    public void SpaceLockRejectsToggleModeOrDisqualifiedOrIdlePolicy()
    {
        var togglePolicy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: true);
        Assert.Equal(HotkeyGestureOutcome.HoldStarted, togglePolicy.Process(RightControl, isKeyDown: true, Ms(0)));
        Assert.False(togglePolicy.TryLockWhileHeld(Ms(50)));

        var idlePolicy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);
        Assert.False(idlePolicy.TryLockWhileHeld(Ms(0)));

        var disqualifiedPolicy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);
        Assert.Equal(HotkeyGestureOutcome.HoldStarted, disqualifiedPolicy.Process(RightControl, isKeyDown: true, Ms(0)));
        Assert.Equal(HotkeyGestureOutcome.Discarded, disqualifiedPolicy.Process(LetterC, isKeyDown: true, Ms(30)));
        Assert.False(disqualifiedPolicy.TryLockWhileHeld(Ms(60)));
    }

    [Fact]
    public void SpaceLockInTrackerConsumesSpaceDownRepeatUpAndPassesThroughExtraModifiersOrOrdinaryTyping()
    {
        var held = new HeldModifierKeys();
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(RightControl, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);

        // Hold RightCtrl -> start PTT.
        var downMods = held.Observe(RightControl, isKeyDown: true, _ => false);
        var started = tracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, downMods);
        Assert.Equal(PushToTalkSignal.Pressed, started.Signal);
        Assert.False(started.IsHandsFree);
        tracker.SetRecordingActive(true);

        // Press Space while holding ONLY RightCtrl -> promotes hands-free and consumes Space down/repeat/up.
        var spaceDown = tracker.Process(Space, isKeyDown: true, HotkeyModifiers.Control, downMods);
        Assert.True(spaceDown.Consume);
        Assert.Equal(PushToTalkSignal.Pressed, spaceDown.Signal);
        Assert.True(spaceDown.IsHandsFree);
        Assert.Equal(DictationRecordRole.Primary, spaceDown.RecordRole);

        var spaceRepeat = tracker.Process(Space, isKeyDown: true, HotkeyModifiers.Control, downMods);
        Assert.True(spaceRepeat.Consume);
        Assert.Null(spaceRepeat.Signal);

        var spaceUp = tracker.Process(Space, isKeyDown: false, HotkeyModifiers.Control, downMods);
        Assert.True(spaceUp.Consume);
        Assert.Null(spaceUp.Signal);

        // Release RightCtrl -> stays active hands-free.
        var releaseMods = held.Observe(RightControl, isKeyDown: false, _ => false);
        var ctrlUp = tracker.Process(RightControl, isKeyDown: false, HotkeyModifiers.Control, releaseMods);
        Assert.Null(ctrlUp.Signal);

        // Typing Space later while hands-free (with RightCtrl NOT held) passes through unconsumed.
        var normalSpaceDown = tracker.Process(Space, isKeyDown: true, HotkeyModifiers.None, HotkeyModifiers.None);
        Assert.False(normalSpaceDown.Consume);
        var normalSpaceUp = tracker.Process(Space, isKeyDown: false, HotkeyModifiers.None, HotkeyModifiers.None);
        Assert.False(normalSpaceUp.Consume);

        tracker.SetRecordingActive(false);

        // Wait past typing-dismissal window before pressing RightCtrl + Shift + Space.
        Thread.Sleep(HotkeyGesturePolicy.OtherKeyDismissalWindow + Ms(50));

        // Extra modifier (RightCtrl + Shift + Space) must NOT lock and must NOT consume Space.
        var ctrlMods = held.Observe(RightControl, isKeyDown: true, _ => false);
        var secondStart = tracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, ctrlMods);
        Assert.Equal(PushToTalkSignal.Pressed, secondStart.Signal);
        tracker.SetRecordingActive(true);

        var ctrlShiftMods = held.Observe(LeftShift, isKeyDown: true, vk => vk == RightControl);
        var shiftSpace = tracker.Process(Space, isKeyDown: true, HotkeyModifiers.Control | HotkeyModifiers.Shift, ctrlShiftMods);
        Assert.False(shiftSpace.Consume);
    }

    [Fact]
    public void SpaceDoesNotLockWhenCancelKeyIsBoundToSpaceWhileRecording()
    {
        var held = new HeldModifierKeys();
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(RightControl, HotkeyModifiers.None),
            new HotkeyBinding(Space, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);

        var downMods = held.Observe(RightControl, isKeyDown: true, _ => false);
        var started = tracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, downMods);
        Assert.Equal(PushToTalkSignal.Pressed, started.Signal);
        tracker.SetRecordingActive(true);
        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + Ms(30));

        var cancelDown = tracker.Process(Space, isKeyDown: true, HotkeyModifiers.Control, downMods);
        Assert.True(cancelDown.Consume);
        Assert.Equal(PushToTalkSignal.Cancelled, cancelDown.Signal);
        Assert.False(cancelDown.IsHandsFree);

        var cancelUp = tracker.Process(Space, isKeyDown: false, HotkeyModifiers.Control, downMods);
        Assert.True(cancelUp.Consume);
        Assert.Null(cancelUp.Signal);
    }

    // ---- #5109 & #5005: Multi-Role Hotkeys, Cross-Key Isolation, Toggle Cross-Stop, Eligibility ----

    [Fact]
    public void MultiRoleTrackerIsolatesInPttSupportsSpaceLockOnModifierSetAndCrossStopsInToggle()
    {
        var held = new HeldModifierKeys();
        var pttTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(RightControl, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk,
            recordUnpolished: new HotkeyBinding(F9, HotkeyModifiers.None),
            recordTranslate: new HotkeyBinding(0, HotkeyModifiers.Alt | HotkeyModifiers.Windows),
            recordTranslateEligible: true);

        // Hold Primary past threshold -> pressing/releasing RecordUnpolished is ignored in PTT mode.
        var rCtrlDown = held.Observe(RightControl, isKeyDown: true, _ => false);
        var primaryDown = pttTracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, rCtrlDown);
        Assert.Equal(PushToTalkSignal.Pressed, primaryDown.Signal);
        Assert.Equal(DictationRecordRole.Primary, primaryDown.RecordRole);
        pttTracker.SetRecordingActive(true);
        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + Ms(30));

        var f9DuringPrimary = pttTracker.Process(F9, isKeyDown: true, HotkeyModifiers.Control, rCtrlDown);
        Assert.False(f9DuringPrimary.Consume);
        Assert.Null(f9DuringPrimary.Signal);
        var f9UpDuringPrimary = pttTracker.Process(F9, isKeyDown: false, HotkeyModifiers.Control, rCtrlDown);
        Assert.False(f9UpDuringPrimary.Consume);
        Assert.Null(f9UpDuringPrimary.Signal);

        var rCtrlUp = held.Observe(RightControl, isKeyDown: false, _ => false);
        var primaryUp = pttTracker.Process(RightControl, isKeyDown: false, HotkeyModifiers.Control, rCtrlUp);
        Assert.Equal(PushToTalkSignal.Released, primaryUp.Signal);
        Assert.Equal(DictationRecordRole.Primary, primaryUp.RecordRole);
        pttTracker.SetRecordingActive(false);
        Thread.Sleep(HotkeyGesturePolicy.OtherKeyDismissalWindow + Ms(50));

        // RecordUnpolished ordinary key emits RecordUnpolished role cleanly.
        var unpolishedDown = pttTracker.Process(F9, isKeyDown: true, HotkeyModifiers.None);
        Assert.True(unpolishedDown.Consume);
        Assert.Equal(PushToTalkSignal.Pressed, unpolishedDown.Signal);
        Assert.Equal(DictationRecordRole.RecordUnpolished, unpolishedDown.RecordRole);
        pttTracker.SetRecordingActive(true);
        var unpolishedUp = pttTracker.Process(F9, isKeyDown: false, HotkeyModifiers.None);
        Assert.Equal(PushToTalkSignal.Released, unpolishedUp.Signal);
        Assert.Equal(DictationRecordRole.RecordUnpolished, unpolishedUp.RecordRole);
        pttTracker.SetRecordingActive(false);

        // Inactive tracks must clear released keys (F9 release must NOT leave Primary blocked past dismissal window).
        Assert.False(pttTracker.HasHeldState);
        Thread.Sleep(HotkeyGesturePolicy.OtherKeyDismissalWindow + Ms(50));
        var primaryAfterF9Mods = held.Observe(RightControl, isKeyDown: true, _ => false);
        var primaryAfterF9 = pttTracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, primaryAfterF9Mods);
        Assert.Equal(PushToTalkSignal.Pressed, primaryAfterF9.Signal);
        Assert.Equal(DictationRecordRole.Primary, primaryAfterF9.RecordRole);
        pttTracker.SetRecordingActive(true);
        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + Ms(30));
        var primaryAfterF9ReleaseMods = held.Observe(RightControl, isKeyDown: false, _ => false);
        Assert.Equal(
            PushToTalkSignal.Released,
            pttTracker.Process(RightControl, isKeyDown: false, HotkeyModifiers.Control, primaryAfterF9ReleaseMods).Signal);
        pttTracker.SetRecordingActive(false);

        // RecordTranslate modifier set (Alt+Win) + Space promotes hands-free with RecordTranslate role.
        held.Clear();
        var altMods = held.Observe(LeftAlt, isKeyDown: true, _ => false);
        pttTracker.Process(LeftAlt, isKeyDown: true, HotkeyModifiers.None, altMods);
        var altWinMods = held.Observe(LeftWindows, isKeyDown: true, vk => vk == LeftAlt);
        var translateStart = pttTracker.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Alt, altWinMods);
        Assert.Equal(PushToTalkSignal.Pressed, translateStart.Signal);
        Assert.Equal(DictationRecordRole.RecordTranslate, translateStart.RecordRole);
        pttTracker.SetRecordingActive(true);

        var translateLock = pttTracker.Process(Space, isKeyDown: true, HotkeyModifiers.Alt | HotkeyModifiers.Windows, altWinMods);
        Assert.True(translateLock.Consume);
        Assert.Equal(PushToTalkSignal.Pressed, translateLock.Signal);
        Assert.True(translateLock.IsHandsFree);
        Assert.True(translateLock.MaskMenuKey);
        Assert.Equal(DictationRecordRole.RecordTranslate, translateLock.RecordRole);

        // Toggle mode: starting with RecordUnpolished and pressing Primary stops preserving RecordUnpolished role.
        var toggleTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(F8, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.Toggle,
            recordUnpolished: new HotkeyBinding(F9, HotkeyModifiers.None),
            recordTranslate: new HotkeyBinding(RightShift, HotkeyModifiers.None),
            recordTranslateEligible: true);

        var toggleStart = toggleTracker.Process(F9, isKeyDown: true, HotkeyModifiers.None);
        Assert.Equal(PushToTalkSignal.Pressed, toggleStart.Signal);
        Assert.Equal(DictationRecordRole.RecordUnpolished, toggleStart.RecordRole);
        toggleTracker.SetRecordingActive(true);
        Assert.Null(toggleTracker.Process(F9, isKeyDown: false, HotkeyModifiers.None).Signal);

        var crossStop = toggleTracker.Process(F8, isKeyDown: true, HotkeyModifiers.None);
        Assert.True(crossStop.Consume);
        Assert.Equal(PushToTalkSignal.Released, crossStop.Signal);
        Assert.Equal(DictationRecordRole.RecordUnpolished, crossStop.RecordRole);
        toggleTracker.SetRecordingActive(false);
        Assert.True(toggleTracker.Process(F8, isKeyDown: false, HotkeyModifiers.None).Consume);
    }

    [Fact]
    public void RecordTranslateStaysUnarmedWhenIneligibleAndStopsCleanlyIfEligibilityDropsMidTake()
    {
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(F8, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk,
            recordTranslate: new HotkeyBinding(F10, HotkeyModifiers.None),
            recordTranslateEligible: false);

        // When ineligible, F10 passes through untouched (including repeats while held).
        var blocked = tracker.Process(F10, isKeyDown: true, HotkeyModifiers.None);
        Assert.False(blocked.Consume);
        Assert.Null(blocked.Signal);

        // Enabling eligibility mid-press does not hijack the already-held press; releasing and re-pressing starts cleanly.
        tracker.SetRecordTranslateEligible(true);
        Assert.False(tracker.Process(F10, isKeyDown: true, HotkeyModifiers.None).Consume);
        Assert.False(tracker.Process(F10, isKeyDown: false, HotkeyModifiers.None).Consume);

        var started = tracker.Process(F10, isKeyDown: true, HotkeyModifiers.None);
        Assert.True(started.Consume);
        Assert.Equal(PushToTalkSignal.Pressed, started.Signal);
        Assert.Equal(DictationRecordRole.RecordTranslate, started.RecordRole);
        tracker.SetRecordingActive(true);

        // Flip eligibility false mid-take -> release MUST still stop the active recording cleanly!
        tracker.SetRecordTranslateEligible(false);
        var stopped = tracker.Process(F10, isKeyDown: false, HotkeyModifiers.None);
        Assert.True(stopped.Consume);
        Assert.Equal(PushToTalkSignal.Released, stopped.Signal);
        Assert.Equal(DictationRecordRole.RecordTranslate, stopped.RecordRole);
        tracker.SetRecordingActive(false);

        // Subsequent press while idle and ineligible stays unarmed.
        var nextBlocked = tracker.Process(F10, isKeyDown: true, HotkeyModifiers.None);
        Assert.False(nextBlocked.Consume);
        Assert.Null(nextBlocked.Signal);
        Assert.False(tracker.Process(F10, isKeyDown: false, HotkeyModifiers.None).Consume);
    }

    // ---- Translation Catalog, Availability, Prompting, Guards, and Ollama Gating ----

    [Fact]
    public void TranslationTargetCatalogNormalizesExcludesAutoAndPreservesDistinctCodes()
    {
        Assert.False(TranslationTargetCatalog.IsSupported("auto"));
        Assert.False(TranslationTargetCatalog.TryResolve("auto", out _));
        Assert.Equal("en", TranslationTargetCatalog.DefaultCode);
        Assert.Equal("en", TranslationTargetCatalog.NormalizeOrDefault("en-US"));
        Assert.Equal("jw", TranslationTargetCatalog.NormalizeOrDefault("jv"));
        Assert.True(TranslationTargetCatalog.TryResolve("yue", out var cantonese));
        Assert.NotNull(cantonese);

        Assert.True(cantonese!.MatchesSpokenLanguage("yue"));
        Assert.False(cantonese.MatchesSpokenLanguage("zh"));
        Assert.False(cantonese.MatchesSpokenLanguage("zh-CN"));

        var nynorsk = TranslationTargetCatalog.ResolveOrDefault("nn");
        Assert.True(nynorsk.MatchesSpokenLanguage("nn"));
        Assert.False(nynorsk.MatchesSpokenLanguage("no"));

        var javanese = TranslationTargetCatalog.ResolveOrDefault("jw");
        Assert.True(javanese.MatchesSpokenLanguage("jw"));
        Assert.True(javanese.MatchesSpokenLanguage("jv"));
        Assert.False(javanese.MatchesSpokenLanguage("id"));

        var spanish = TranslationTargetCatalog.ResolveOrDefault("es");
        Assert.True(spanish.MatchesSpokenLanguage("es"));
        Assert.True(spanish.MatchesSpokenLanguage("es-MX"));
        Assert.False(spanish.MatchesSpokenLanguage("auto"));
        Assert.False(spanish.MatchesSpokenLanguage("en"));
    }

    [Fact]
    public void TranslationAvailabilityAllowsOnlyCloudProvidersOrHostedOllama()
    {
        Assert.False(TranslationAvailability.Evaluate(null).IsAvailable);
        Assert.False(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.None, null)).IsAvailable);
        Assert.False(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.EgOne, EgOneModelCatalog.FullId)).IsAvailable);

        // Cloud providers require a valid non-empty cloud model.
        Assert.True(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.OpenAI, "gpt-4o-mini")).IsAvailable);
        Assert.True(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.Anthropic, "claude-haiku-4-5")).IsAvailable);
        Assert.True(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.Gemini, "gemini-2.5-flash")).IsAvailable);
        Assert.False(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.OpenAI, null)).IsAvailable);
        Assert.False(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.OpenAI, EgOneModelCatalog.FullId)).IsAvailable);

        // Local Ollama is ineligible; hosted Ollama (:cloud / -cloud or probed remote_host) is eligible.
        Assert.False(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.Ollama, "qwen3:8b")).IsAvailable);
        Assert.True(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.Ollama, "gpt-oss:20b-cloud")).IsAvailable);
        Assert.True(TranslationAvailability.Evaluate(new PolishPreferences(PolishProvider.Ollama, "glm-5.2:cloud")).IsAvailable);
        Assert.True(TranslationAvailability.Evaluate(
            new PolishPreferences(PolishProvider.Ollama, "custom-alias"),
            ollamaModelIsRemote: true).IsAvailable);
        Assert.False(TranslationAvailability.Evaluate(
            new PolishPreferences(PolishProvider.Ollama, "gpt-oss:20b-cloud"),
            ollamaModelIsRemote: false).IsAvailable);
    }

    [Fact]
    public async Task CloudAndRemoteOllamaTranslateWhileLocalOllamaNeverTranslates()
    {
        var japanese = TranslationTargetCatalog.ResolveOrDefault("ja");
        var spoken = new ProcessedText(DictationSessionId.Create(), "Please schedule the design review meeting for Thursday afternoon around three.");

        var openAiHandler = new ScriptedHandler(_ => JsonResponse(
            """{"choices":[{"finish_reason":"stop","message":{"content":"デザインレビュー会議を木曜日の午後3時頃に予定してください。"}}]}"""));
        await using var openAi = new OpenAiPolishProvider(
            new FakeApiKeyStore(PolishProvider.OpenAI, "unit-test-key"),
            modelId: "gpt-4o-mini",
            messageHandler: openAiHandler);

        var openAiResult = await openAi.TryPolishAsync(new PolishRequest(
            spoken,
            RecognitionLanguage: "en",
            TargetAppName: "Slack",
            TranslationTarget: japanese));

        Assert.Equal(PolishAttemptStatus.Polished, openAiResult.Status);
        Assert.Contains("Japanese", openAiHandler.Exchanges[0].Body, StringComparison.Ordinal);
        Assert.Contains("Transcript to translate:", openAiHandler.Exchanges[0].Body, StringComparison.Ordinal);
        Assert.Contains("Slack", openAiHandler.Exchanges[0].Body, StringComparison.Ordinal);

        // Hosted Ollama (remote_host != null) uses CloudPolishPrompt translation prompt.
        var remoteHandler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? JsonResponse("""{"models":[{"name":"gpt-oss:20b-cloud","remote_host":"https://ollama.com","capabilities":["completion"]}]}""")
            : JsonResponse("""{"message":{"role":"assistant","content":"会議は木曜日です。"},"done_reason":"stop"}"""));
        await using var remoteOllama = new OllamaPolishProvider(
            new OllamaPolishOptions(null, "gpt-oss:20b-cloud"),
            remoteHandler);

        var remoteResult = await remoteOllama.TryPolishAsync(new PolishRequest(
            spoken,
            RecognitionLanguage: "en",
            TranslationTarget: japanese));

        Assert.Equal(PolishAttemptStatus.Polished, remoteResult.Status);
        var remoteChat = Assert.Single(remoteHandler.Exchanges, e => e.Uri.AbsolutePath == "/api/chat");
        Assert.Contains("Transcript to translate:", remoteChat.Body, StringComparison.Ordinal);
        Assert.Contains("Japanese", remoteChat.Body, StringComparison.Ordinal);

        // Local Ollama MUST ignore TranslationTarget and keep OllamaLocalPrompt.
        var localHandler = new ScriptedHandler(request => request.Method == HttpMethod.Get
            ? JsonResponse("""{"models":[{"name":"qwen3:8b","capabilities":["completion"]}]}""")
            : JsonResponse("""{"message":{"role":"assistant","content":"Please schedule the design review meeting."},"done_reason":"stop"}"""));
        await using var localOllama = new OllamaPolishProvider(
            new OllamaPolishOptions(null, "qwen3:8b"),
            localHandler);

        var localResult = await localOllama.TryPolishAsync(new PolishRequest(
            spoken,
            RecognitionLanguage: "en",
            TranslationTarget: japanese));

        Assert.Equal(PolishAttemptStatus.Polished, localResult.Status);
        var localChat = Assert.Single(localHandler.Exchanges, e => e.Uri.AbsolutePath == "/api/chat");
        Assert.Contains("Transcript to clean:", localChat.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Transcript to translate:", localChat.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void PolishOutputGuardIsTranslationAwareWithoutDroppingSafetyChecks()
    {
        // Question flip check is skipped for translations without mistaking shortening for question flip.
        var englishQuestion = "What time should we meet tomorrow?";
        var japaneseQuestion = "明日の朝、会議室に何時に集合しますか";
        Assert.Equal(
            PolishOutputVerdict.RefusedQuestionFlip,
            PolishOutputGuard.Review(englishQuestion, japaneseQuestion, inferQuestionFromOpening: true, isTranslation: false).Verdict);
        Assert.Equal(
            PolishOutputVerdict.Accepted,
            PolishOutputGuard.Review(englishQuestion, japaneseQuestion, inferQuestionFromOpening: false, isTranslation: true).Verdict);

        // Compact CJK translation of a long English sentence passes when isTranslation is true,
        // even though non-translation polish rejects it under MinimumSurvivingFraction.
        var longEnglishQuestion = "What time should we meet tomorrow morning at the main conference room downstairs";
        var compactJapaneseQuestion = "明日の朝、何時に会いますか?";
        Assert.Equal(
            PolishOutputVerdict.RefusedGutted,
            PolishOutputGuard.Review(longEnglishQuestion, compactJapaneseQuestion, inferQuestionFromOpening: true, isTranslation: false).Verdict);
        Assert.Equal(
            PolishOutputVerdict.Accepted,
            PolishOutputGuard.Review(longEnglishQuestion, compactJapaneseQuestion, inferQuestionFromOpening: false, isTranslation: true).Verdict);

        // Dangerous shapes (empty, code, missing URL/number symbols) are still refused when translating!
        Assert.Equal(
            PolishOutputVerdict.RefusedEmpty,
            PolishOutputGuard.Review("Hello world", "   ", inferQuestionFromOpening: false, isTranslation: true).Verdict);
        Assert.Equal(
            PolishOutputVerdict.RefusedCodeShape,
            PolishOutputGuard.Review("Please check the bug.", "```csharp\nvar x = 1;\n```", inferQuestionFromOpening: false, isTranslation: true).Verdict);
        Assert.Equal(
            PolishOutputVerdict.RefusedSymbolDrop,
            PolishOutputGuard.Review("Open https://example.com and check issue #42", "Abre el enlace y revisa el problema", inferQuestionFromOpening: false, isTranslation: true).Verdict);
    }

    // ---- Pipeline End-to-End: SkipPolish, Translate Short/Same-Language, Session Freezing ----

    [Fact]
    public async Task TranscriptFinalizerEnforcesSkipPolishAndTranslateRules()
    {
        var allOn = new DeterministicTextOptions(
            WordCorrectionEnabled: true,
            FillerRemovalEnabled: true,
            EmojiFormatterEnabled: true,
            SpokenPunctuationEnabled: false);
        var provider = new RecordingPolishProvider(_ => "Hola mundo bonito.");
        var (finalizer, effects) = BuildFinalizer();
        var setup = new PolishSetup(provider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu);
        IReadOnlyList<CustomWordEntry> customWords = [new CustomWordEntry("envy wisper", "EnviousWispr")];
        var spanish = TranslationTargetCatalog.ResolveOrDefault("es");

        // 1. SkipPolish: deterministic cleanup runs, AI Polish is skipped completely.
        var unpolished = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), "um envy wisper is ready today", "whisper", DetectedLanguage: "en"),
            customWords,
            allOn,
            SnippetVocabulary.Empty,
            setup,
            targetAppName: "Notes",
            enabledVocabularyPackIds: [],
            vocabularyPackOverrides: new Dictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>(),
            persistRecoveryText: true,
            DictationPolishIntent.SkipPolish,
            translationTarget: null,
            CancellationToken.None);

        Assert.Equal("EnviousWispr is ready today", unpolished.Processed.Output.Text);
        Assert.Null(unpolished.Polish);
        Assert.Equal(0, provider.Calls);

        // 2. Translate: long English transcript translates into Spanish target.
        var translated = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), "hello world today now", "whisper", DetectedLanguage: "en", RecognitionLanguage: "auto"),
            [],
            allOn,
            SnippetVocabulary.Empty,
            setup,
            targetAppName: "Mail",
            enabledVocabularyPackIds: [],
            vocabularyPackOverrides: new Dictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>(),
            persistRecoveryText: true,
            DictationPolishIntent.Translate,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.Equal(1, provider.Calls);
        Assert.Equal(spanish, provider.LastRequest?.TranslationTarget);
        Assert.Equal("Hola mundo bonito.", translated.Processed.Output.Text);

        // 3. Same spoken language ("es" -> "es"): polishes in source language with TranslationTarget cleared.
        var sameLanguage = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), "buenos dias amigos todos", "whisper", DetectedLanguage: "es", RecognitionLanguage: "auto"),
            [],
            allOn,
            SnippetVocabulary.Empty,
            setup,
            targetAppName: null,
            enabledVocabularyPackIds: [],
            vocabularyPackOverrides: new Dictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>(),
            persistRecoveryText: true,
            DictationPolishIntent.Translate,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.Equal(2, provider.Calls);
        Assert.Null(provider.LastRequest?.TranslationTarget);

        // 4. Short utterance (<= 3 words): stays in source language without LLM translation.
        var shortTake = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), "yes okay", "whisper", DetectedLanguage: "en"),
            [],
            allOn,
            SnippetVocabulary.Empty,
            setup,
            targetAppName: null,
            enabledVocabularyPackIds: [],
            vocabularyPackOverrides: new Dictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>(),
            persistRecoveryText: true,
            DictationPolishIntent.Translate,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.Equal(2, provider.Calls);
        Assert.Equal("yes okay", shortTake.Processed.Output.Text);
        Assert.NotEmpty(effects.Saved);

        // 5. A translated take from an engine that reports no language: History is told what the words say.
        var spokenGerman = new Transcript(
            DictationSessionId.Create(),
            "guten morgen zusammen wir treffen uns heute um drei uhr im grossen raum",
            ParakeetModelIds.Final,
            DetectedLanguage: "en",
            RecognitionLanguage: "auto");
        var germanTake = await finalizer.FinalizeAsync(
            spokenGerman,
            [],
            allOn,
            SnippetVocabulary.Empty,
            setup,
            targetAppName: null,
            enabledVocabularyPackIds: [],
            vocabularyPackOverrides: new Dictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>(),
            persistRecoveryText: true,
            DictationPolishIntent.Translate,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.Equal("es", germanTake.TranslatedLanguageCode);
        Assert.Equal("de", DeliveryLanguagePolicy.SpokenLanguageIfTranslated(germanTake, spokenGerman));
        Assert.Null(DeliveryLanguagePolicy.SpokenLanguageIfTranslated(shortTake, spokenGerman));
    }

    [Fact]
    public async Task ComposedSessionFreezesIntentPerTakeAcrossMidTakeChangeAndEscapeRecovery()
    {
        var world = ComposedSessionWorld.Create("hello world today now");
        var provider = new RecordingPolishProvider(request => request.TranslationTarget is { } target
            ? $"Translated({target.Code}): {request.Input.Text}"
            : $"Polished: {request.Input.Text}");
        world.Polish = new PolishSetup(provider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu);
        var spanish = TranslationTargetCatalog.ResolveOrDefault("es");
        var french = TranslationTargetCatalog.ResolveOrDefault("fr");

        // Take 1: Start as SkipPolish; even with PolishSetup present, polish is skipped.
        await world.Coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: false,
            DictationPolishIntent.SkipPolish);
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Released);

        Assert.Single(world.Delivery.Requests);
        Assert.Equal("hello world today now", world.Delivery.Requests[0].Text.Text);
        Assert.Equal(0, provider.Calls);

        // Take 2: Start as Translate -> Spanish with EscapeRecovery enabled; Escape recovers frozen translation!
        world.Dictation = world.Dictation with { EscapeRecoveryEnabled = true };
        world.Engine.Hold = true;
        await world.Coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: false,
            DictationPolishIntent.Translate,
            spanish);
        // Simulate promotion (Space lock mid-take) -> must keep Translate/Spanish frozen!
        await world.Coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: true);
        // Simulate changing target preference mid-take before releasing -> must keep Spanish!
        world.Dictation = world.Dictation with { TranslationTargetLanguage = "fr" };

        var cancelTask = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);
        await world.Engine.Entered.Task.WaitAsync(Patience);
        world.Engine.Release();
        await cancelTask.WaitAsync(Patience);
        Assert.True(await world.Coordinator.WaitForInFlightOnExitAsync(Patience));

        Assert.Equal(1, provider.Calls);
        Assert.Equal("es", provider.LastRequest?.TranslationTarget?.Code);
        Assert.Contains(world.HistoryStore.Added, entry => entry.Text == "Translated(es): hello world today now" && !entry.WasDelivered);

        // Take 3: Accepted translation updates delivery & history language to target while keeping source OriginalText.
        world.Dictation = world.Dictation with { TranslationTargetLanguage = "es" };
        await world.Coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: false,
            DictationPolishIntent.Translate,
            spanish);
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Released);

        Assert.Equal(2, world.Delivery.Requests.Count);
        var translatedDelivery = world.Delivery.Requests[1];
        Assert.Equal("Translated(es): hello world today now", translatedDelivery.Text.Text);
        Assert.Equal("es", translatedDelivery.LanguageCode);
        Assert.Equal("es", translatedDelivery.LockedLanguageCode);
        Assert.True(translatedDelivery.EngineDetectsLanguage);

        var translatedHistory = Assert.Single(
            world.HistoryStore.Added,
            entry => entry.Text == "Translated(es): hello world today now" && entry.WasDelivered);
        Assert.Equal("es", translatedHistory.LanguageCode);
        Assert.Equal("hello world today now", translatedHistory.OriginalText);
        Assert.Equal("en", translatedHistory.SpokenLanguageCode);

        // A take that was not translated, and a recovered translation: only the translation says what was spoken.
        Assert.All(world.HistoryStore.Added, entry =>
            Assert.Equal(entry.Text.StartsWith("Translated(", StringComparison.Ordinal) ? "en" : null, entry.SpokenLanguageCode));
    }

    [Fact]
    public async Task FinalizerAndStartupReplayPreserveFrozenPolishIntentAndTargetLanguage()
    {
        var legacyJson = """{"SessionId":{"Value":"11111111-1111-1111-1111-111111111111"},"SampleRate":16000,"Channels":1,"LanguageCode":"en","AutoLanguageDetection":false,"CreatedAt":"2026-01-01T00:00:00+00:00","Version":1}""";
        var legacyHeader = JsonSerializer.Deserialize<RecoverySpoolHeader>(legacyJson, JsonSerializerOptions.Web);
        Assert.NotNull(legacyHeader);
        Assert.Equal(DictationPolishIntent.Configured, legacyHeader!.PolishIntent);
        Assert.Null(legacyHeader.TranslationTargetLanguage);

        var spoolStore = new InMemoryRecoverySpoolStore();
        var historyStore = new FakeHistoryStore();
        var logger = new RecordingLogger();
        var persistence = new SessionPersistence(
            new FakeRecoveryStore(),
            historyStore,
            logger,
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects(),
            recoverySpoolStore: spoolStore);

        var skipSessionId = DictationSessionId.Create();
        await persistence.CommitOrOpenAudioSpoolAsync(
            skipSessionId,
            DictationPreferences.Default,
            canPersistRecovery: true,
            DictationPolishIntent.SkipPolish,
            translationTargetLanguage: null);
        Assert.Equal(DictationPolishIntent.SkipPolish, spoolStore.LastOpenedHeader?.PolishIntent);
        Assert.Null(spoolStore.LastOpenedHeader?.TranslationTargetLanguage);

        var translateSessionId = DictationSessionId.Create();
        await persistence.CommitOrOpenAudioSpoolAsync(
            translateSessionId,
            DictationPreferences.Default,
            canPersistRecovery: true,
            DictationPolishIntent.Translate,
            translationTargetLanguage: "es");
        Assert.Equal(DictationPolishIntent.Translate, spoolStore.LastOpenedHeader?.PolishIntent);
        Assert.Equal("es", spoolStore.LastOpenedHeader?.TranslationTargetLanguage);

        // Seed orphaned SkipPolish + Translate spools and replay via StartupRecoveryReplayCoordinator.
        var skipOrphanId = DictationSessionId.Create();
        var translateOrphanId = DictationSessionId.Create();
        spoolStore.AddOrphan(
            new RecoverySpoolHeader(skipOrphanId, 16_000, 1, "en", AutoLanguageDetection: false, DateTimeOffset.UtcNow, PolishIntent: DictationPolishIntent.SkipPolish),
            new float[16_000]);
        spoolStore.AddOrphan(
            new RecoverySpoolHeader(translateOrphanId, 16_000, 1, "en", AutoLanguageDetection: false, DateTimeOffset.UtcNow, PolishIntent: DictationPolishIntent.Translate, TranslationTargetLanguage: "es"),
            new float[16_000]);

        var provider = new RecordingPolishProvider(request => request.TranslationTarget is { } target
            ? $"Translated({target.Code}): {request.Input.Text}"
            : $"Polished: {request.Input.Text}");
        var setup = new PolishSetup(provider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu);
        var (finalizer, _) = BuildFinalizer();
        var replayEngine = new FakeEngine("hello world today now");
        replayEngine.Words.Enqueue("hello skip polish today now");
        replayEngine.Words.Enqueue("hello translate replay today now");
        using var coordinator = new StartupRecoveryReplayCoordinator(
            spoolStore,
            () => replayEngine,
            finalizer,
            persistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, setup),
            () => HistoryPreferences.Default,
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false);

        var summary = await coordinator.ReplayPendingSpoolsAsync();
        Assert.Equal(2, summary.FoundCount);
        Assert.Equal(2, summary.SavedCount);
        Assert.Equal(1, provider.Calls);
        Assert.Equal("es", provider.LastRequest?.TranslationTarget?.Code);

        var skipEntry = Assert.Single(historyStore.Added, entry => entry.Text == "hello skip polish today now");
        Assert.Equal("en", skipEntry.LanguageCode);
        Assert.False(skipEntry.WasPolished);

        var translateEntry = Assert.Single(historyStore.Added, entry => entry.Text == "Translated(es): hello translate replay today now");
        Assert.Equal("es", translateEntry.LanguageCode);
        Assert.Equal("en", translateEntry.SpokenLanguageCode);
        Assert.Null(skipEntry.SpokenLanguageCode);
        Assert.Equal("hello translate replay today now", translateEntry.OriginalText);
        Assert.True(translateEntry.WasPolished);

        // If user switched to a non-translating provider (or local Ollama) before replay, never mislabel output as translated.
        var localOnlySpool = DictationSessionId.Create();
        spoolStore.AddOrphan(
            new RecoverySpoolHeader(localOnlySpool, 16_000, 1, "en", AutoLanguageDetection: false, DateTimeOffset.UtcNow, PolishIntent: DictationPolishIntent.Translate, TranslationTargetLanguage: "es"),
            new float[16_000]);
        var localOnlyProvider = new NonTranslatingPolishProvider("Cleaned source text");
        replayEngine.Words.Enqueue("hello local fallback today now");
        using var localCoordinator = new StartupRecoveryReplayCoordinator(
            spoolStore,
            () => replayEngine,
            finalizer,
            persistence,
            () => new FinalizationOptions([], DeterministicTextOptions.From(DictationPreferences.Default), SnippetVocabulary.Empty, new PolishSetup(localOnlyProvider, UsesLocalRuntime: true, RuntimeResourceKind.Cpu)),
            () => HistoryPreferences.Default,
            () => DictationPreferences.Default,
            logger,
            TimeProvider.System,
            RecoveryReplayStatusCallbacks.FromStatusSink(_ => { }),
            () => false);

        var localSummary = await localCoordinator.ReplayPendingSpoolsAsync();
        Assert.Equal(1, localSummary.SavedCount);
        Assert.Null(localOnlyProvider.LastRequest?.TranslationTarget);
        var localEntry = Assert.Single(historyStore.Added, entry => entry.Text == "Cleaned source text");
        Assert.Equal("en", localEntry.LanguageCode);
        Assert.Equal("hello local fallback today now", localEntry.OriginalText);
    }

    [Fact]
    public void TrackerPinsOrdinaryKeyRepeatsAndHandlesCompletedChordTransition()
    {
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(F8, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk,
            recordUnpolished: new HotkeyBinding(F8, HotkeyModifiers.Shift));

        // 1. Key repeat pinning: start F8, then hold Shift while F8 repeats -> must stay on Primary (F8), not switch to Shift+F8.
        var f8Down = tracker.Process(F8, isKeyDown: true, HotkeyModifiers.None);
        Assert.Equal(PushToTalkSignal.Pressed, f8Down.Signal);
        Assert.Equal(DictationRecordRole.Primary, f8Down.RecordRole);
        tracker.SetRecordingActive(true);

        var f8RepeatWithShift = tracker.Process(F8, isKeyDown: true, HotkeyModifiers.Shift);
        Assert.True(f8RepeatWithShift.Consume);
        Assert.Null(f8RepeatWithShift.Signal);

        var f8UpWithShift = tracker.Process(F8, isKeyDown: false, HotkeyModifiers.Shift);
        Assert.True(f8UpWithShift.Consume);
        Assert.Equal(PushToTalkSignal.Released, f8UpWithShift.Signal);
        Assert.Equal(DictationRecordRole.Primary, f8UpWithShift.RecordRole);
        tracker.SetRecordingActive(false);

        // Repeat of an unconsumed ordinary key press when Shift is added mid-hold stays unconsumed.
        var f10Down = tracker.Process(F10, isKeyDown: true, HotkeyModifiers.None);
        Assert.False(f10Down.Consume);
        var f10RepeatWithShift = tracker.Process(F10, isKeyDown: true, HotkeyModifiers.Shift);
        Assert.False(f10RepeatWithShift.Consume);
        Assert.Null(f10RepeatWithShift.Signal);
        Assert.False(tracker.Process(F10, isKeyDown: false, HotkeyModifiers.Shift).Consume);

        // 2. Completed chord transition: RightCtrl -> LeftWin (completing Ctrl+Win) discards tentative Primary and starts RecordTranslate.
        var held = new HeldModifierKeys();
        var chordTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(RightControl, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk,
            recordTranslate: new HotkeyBinding(0, HotkeyModifiers.Control | HotkeyModifiers.Windows),
            recordTranslateEligible: true);

        var ctrlMods = held.Observe(RightControl, isKeyDown: true, _ => false);
        var tentativePrimary = chordTracker.Process(RightControl, isKeyDown: true, HotkeyModifiers.None, ctrlMods);
        Assert.Equal(PushToTalkSignal.Pressed, tentativePrimary.Signal);
        Assert.Equal(DictationRecordRole.Primary, tentativePrimary.RecordRole);
        chordTracker.SetRecordingActive(true);

        var ctrlWinMods = held.Observe(LeftWindows, isKeyDown: true, vk => vk == RightControl);
        var chordTransition = chordTracker.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Control, ctrlWinMods);
        Assert.Equal(PushToTalkSignal.Discarded, chordTransition.Signal);
        Assert.Equal(DictationRecordRole.Primary, chordTransition.RecordRole);
        Assert.NotNull(chordTracker.NextDeadline);

        chordTracker.SetRecordingActive(false);
        var chordStart = chordTracker.TickDecision();
        Assert.NotNull(chordStart);
        Assert.Equal(PushToTalkSignal.Pressed, chordStart!.Value.Signal);
        Assert.Equal(DictationRecordRole.RecordTranslate, chordStart.Value.RecordRole);
        chordTracker.SetRecordingActive(true);

        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + Ms(30));
        var releaseWinMods = held.Observe(LeftWindows, isKeyDown: false, vk => vk == RightControl);
        var chordStop = chordTracker.Process(LeftWindows, isKeyDown: false, HotkeyModifiers.Control | HotkeyModifiers.Windows, releaseWinMods);
        Assert.Equal(PushToTalkSignal.Released, chordStop.Signal);
        Assert.Equal(DictationRecordRole.RecordTranslate, chordStop.RecordRole);
        chordTracker.SetRecordingActive(false);

        var releaseCtrlMods = held.Observe(RightControl, isKeyDown: false, _ => false);
        chordTracker.Process(RightControl, isKeyDown: false, HotkeyModifiers.Control, releaseCtrlMods);
        Assert.False(chordTracker.HasHeldState);
    }

    // ---- Static XAML & SearchableSettings & Hook Reconfiguration Checks ----

    [Fact]
    public void KeybindsUiSearchableSettingsAndAppReconfigurationAreWired()
    {
        var root = FindRepositoryRoot();
        var xaml = AppXamlSources.ReadMainWindowAndPagesText(root);
        var searchCatalogCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "SettingsSearchCatalog.cs"));
        var appCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.xaml.cs"));

        foreach (var field in new[] { "ChangeRecordUnpolishedHotkeyButton", "ChangeRecordTranslateHotkeyButton" })
        {
            var declaration = Regex.Match(xaml, $"<controls:ShortcutField [^>]*x:Name=\"{field}\"[^>]*/>");
            Assert.True(declaration.Success, $"Missing {field} in SettingsPageView.xaml.");
            Assert.Contains("ShortcutChanged=\"ShortcutField_ShortcutChanged\"", declaration.Value, StringComparison.Ordinal);
        }

        Assert.Contains("x:Name=\"RecordTranslateLanguageComboBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OpenAiPolishFromKeybindsLink\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Record without AI Polish", searchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("Record and translate", searchCatalogCs, StringComparison.Ordinal);
        Assert.Contains("SyncPushToTalkHookWithSettings(", appCs, StringComparison.Ordinal);
    }

    private static (TranscriptFinalizer Finalizer, SimpleFinalizerEffects Effects) BuildFinalizer()
    {
        var effects = new SimpleFinalizerEffects();
        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            new PolishExecutor(new FakeAdmission(), effects, () => []),
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                TimeProvider.System,
                () => CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(30)));
        return (finalizer, effects);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Repository root could not be located.");
    }

    private static HttpResponseMessage JsonResponse(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class FakeApiKeyStore(PolishProvider expected, string? value) : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider requestedProvider) =>
            requestedProvider == expected && value is not null
                ? ApiKeyReadResult.Found(value)
                : ApiKeyReadResult.Missing;

        public void Store(PolishProvider requestedProvider, string newValue) => throw new NotSupportedException();

        public void Delete(PolishProvider requestedProvider) => throw new NotSupportedException();
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Exchanges { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Exchanges.Add((request.RequestUri ?? throw new InvalidOperationException(), body));
            return responder(request);
        }
    }

    private sealed class RecordingPolishProvider(Func<PolishRequest, string> responder) : IPolishProvider
    {
        public string ProviderId => "recording";

        public int Calls { get; private set; }

        public PolishRequest? LastRequest { get; private set; }

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(new PolishResult(
                request.Input with { Text = responder(request) },
                PolishAttemptStatus.Polished));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NonTranslatingPolishProvider(string output) : IPolishProvider
    {
        public string ProviderId => "local-only";

        public bool SupportsTranslation => false;

        public PolishRequest? LastRequest { get; private set; }

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new PolishResult(
                request.Input with { Text = output },
                PolishAttemptStatus.Polished,
                WasTranslated: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SimpleFinalizerEffects : ITranscriptFinalizationEffects
    {
        public List<string> Saved { get; } = [];

        public void RecordDeterministicProcessingStarted()
        {
        }

        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly)
        {
        }

        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken)
        {
            Saved.Add(output.Text);
            return Task.CompletedTask;
        }

        public void RecordPolishStarted(string providerId)
        {
        }

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds)
        {
        }

        public void RecordPolishRefused()
        {
        }

        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false)
        {
        }
    }

    private sealed class NullPersistenceEffects : ISessionPersistenceEffects
    {
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered)
        {
        }

        public void ClearRecoveredText()
        {
        }

        public void NotifyHistoryChanged()
        {
        }
    }

    private sealed class InMemoryRecoverySpoolStore : IRecoverySpoolStore
    {
        private readonly Dictionary<string, (RecoverySpoolHeader Header, float[] Samples)> _orphans = new(StringComparer.OrdinalIgnoreCase);

        public string DirectoryPath => Path.Combine(Path.GetTempPath(), "ew-in-memory-spools");

        public RecoverySpoolHeader? LastOpenedHeader { get; private set; }

        public void AddOrphan(RecoverySpoolHeader header, float[] samples) =>
            _orphans[Path.Combine(DirectoryPath, $"{header.SessionId.Value:N}.ewrec")] = (header, samples);

        public Task<IRecoverySpoolWriter?> OpenSessionAsync(
            RecoverySpoolHeader header,
            bool canPersistRecovery,
            CancellationToken cancellationToken = default)
        {
            LastOpenedHeader = header;
            if (!canPersistRecovery)
            {
                return Task.FromResult<IRecoverySpoolWriter?>(null);
            }

            var path = Path.Combine(DirectoryPath, $"{header.SessionId.Value:N}.ewrec");
            return Task.FromResult<IRecoverySpoolWriter?>(new InMemorySpoolWriter(header.SessionId, path));
        }

        public IReadOnlyList<RecoverySpoolMetadata> ListOrphanSpools() =>
            _orphans.Select(pair => new RecoverySpoolMetadata(
                pair.Value.Header.SessionId,
                pair.Key,
                pair.Value.Header.CreatedAt,
                pair.Value.Header.SampleRate,
                pair.Value.Header.Channels,
                pair.Value.Header.LanguageCode,
                pair.Value.Header.AutoLanguageDetection,
                RecoverySpoolStatus.Finalizing,
                pair.Value.Samples.Length,
                pair.Value.Samples.Length * sizeof(float))).ToArray();

        public Task<RecoverySpoolReadResult> ReadAsync(string filePath, CancellationToken cancellationToken = default) =>
            _orphans.TryGetValue(filePath, out var item)
                ? Task.FromResult(new RecoverySpoolReadResult(true, item.Header, item.Samples, RecoverySpoolStatus.Finalizing, false, SampleCount: item.Samples.Length))
                : Task.FromResult(new RecoverySpoolReadResult(false, null, [], RecoverySpoolStatus.Recording, false, "Missing"));

        public Task<bool> DeleteSessionAsync(DictationSessionId sessionId)
        {
            var path = Path.Combine(DirectoryPath, $"{sessionId.Value:N}.ewrec");
            return Task.FromResult(_orphans.Remove(path));
        }

        public Task<bool> DeleteFileAsync(string filePath) => Task.FromResult(_orphans.Remove(filePath));

        private sealed class InMemorySpoolWriter(DictationSessionId sessionId, string filePath) : IRecoverySpoolWriter
        {
            public DictationSessionId SessionId { get; } = sessionId;

            public string FilePath { get; } = filePath;

            public long SamplesWritten { get; private set; }

            public void EnqueueSamples(ReadOnlyMemory<float> samples) => SamplesWritten += samples.Length;

            public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task MarkFinalizingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task DiscardAndDeleteAsync() => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
