namespace EnviousWispr.Core.Diagnostics;

public enum AppEventCode
{
    ApplicationStarting,
    ApplicationRunRecovered,
    ApplicationHeartbeatFailed,

    /// <summary>
    /// The run state could not record whether a dictation was in flight.
    /// </summary>
    /// <remarks>
    /// SEPARATE FROM THE HEARTBEAT, because they fail for the same reason and mean different things.
    /// A missed heartbeat costs a timestamp. A missed dictation edge costs the ONE signal that
    /// separates "your words are gone" from "your computer restarted", so a run that logs this is a
    /// run whose lost-dictation warning cannot be trusted in either direction.
    /// </remarks>
    ApplicationRunStateEdgeFailed,
    ApplicationCleanShutdown,

    /// <summary>The shutdown ended with something still running - a command, a notification, a hold - and tore nothing down beside it.</summary>
    ApplicationShutdownUnclean,

    /// <summary>The exit budget ran out with work still outstanding; what it used was kept, and the host was told to end.</summary>
    ApplicationExitEscalated,
    DuplicateInstanceRejected,
    DuplicateInstanceActivated,
    SettingsLoaded,
    SettingsCreated,
    SettingsMigrated,
    SettingsRecovered,
    SettingsReset,
    SettingsNewerVersionPreserved,
    /// <summary>
    /// The launch's startup work has finished: recovery, hotkey, speech engine and the installed-model check.
    /// NOT when the window appears, which is <see cref="WindowShown"/>. The name is kept for old log lines.
    /// </summary>
    ShellShown,
    ShellClosed,
    HotkeyReady,
    HotkeyFailed,
    QuickAddRequested,
    QuickAddPrepared,
    DictationRecordingStarted,

    /// <summary>
    /// A push-to-talk signal had to wait for the command ahead of it, or for an outside holder of the
    /// session gate, before it ran.
    /// </summary>
    /// <remarks>
    /// THE EVIDENCE THAT THE WINDOW WAS ENTERED. A key-up that lands while the press is still starting
    /// used to be discarded; it is now queued (#86, #148). A journey that wants to prove the queue did
    /// its job needs the app to say the signal actually waited, because from outside the process a
    /// quick tap that happened to land after the press finished looks identical to one that did not.
    /// </remarks>
    DictationSignalQueued,

    /// <summary>
    /// How a key press split between opening the microphone and starting the stream.
    /// </summary>
    /// <remarks>
    /// EMITTED TO DECIDE WHETHER HOLDING THE DEVICE OPEN BETWEEN DICTATIONS IS WORTH BUILDING. That
    /// idea only helps if OPENING is the slow half, and nobody has measured which half is slow. If
    /// opening turns out to be cheap, the feature buys nothing and the privacy question it raises -
    /// whether an open microphone lights the Windows in-use indicator - never has to be asked.
    ///
    /// TWO CODES RATHER THAN ONE EMITTED TWICE. The same name on consecutive lines with two numbers
    /// is a puzzle for whoever reads the log, and the order is the only thing distinguishing them -
    /// which is exactly the sort of detail that survives until someone reverses it.
    /// </remarks>
    CaptureDeviceOpened,

    /// <summary>How long the stream took to start, after the device was already open.</summary>
    /// <remarks>The half that warming CANNOT remove, and therefore the floor on a key press.</remarks>
    CaptureStreamStarted,
    DictationCaptureFinalized,
    DictationTranscriptionStarted,
    DictationTranscriptionCompleted,
    DictationTranscriptionDegraded,
    DictationTranscriptionFailed,
    DeterministicProcessingStarted,
    DeterministicProcessingCompleted,
    DeterministicProcessingDegraded,

    /// <summary>One deterministic cleanup stage reported what it did.</summary>
    /// <remarks>
    /// SEPARATE FROM THE SUMMARY PAIR ABOVE, which say only that the whole pass finished and
    /// how long it took. A pass that skipped all five stages and one that did five jobs
    /// quickly are the same line there, and "do custom words work" is exactly the question
    /// that difference answers. The pipeline has always produced a receipt per stage; this is
    /// where it stops being thrown away.
    /// </remarks>
    DeterministicStageObserved,

    /// <summary>At launch, warming one deterministic cleanup stage threw; the Stage field names which (#239).</summary>
    /// <remarks>
    /// The warm-up runs a fixed made-up sentence, so this carries no dictated text. The stage still runs on
    /// every dictation under its own deadline; a failure here only means its first call was not paid early.
    /// </remarks>
    DeterministicStageWarmUpFailed,
    PolishStarted,
    PolishCompleted,
    PolishDegraded,
    PolishRuntimeStarted,
    PolishRuntimeReady,
    PolishRuntimeDegraded,
    TextDeliveryStarted,
    TextDeliveryCompleted,
    TextDeliveryClipboardFallback,
    TextDeliveryRefused,
    TextDeliveryFailed,

    /// <summary>A delivery borrowed the clipboard and could not give it back: it may hold the dictated words, or nothing, in place of what the person had (#242). Written beside the delivery's own line, by every caller.</summary>
    TextDeliveryClipboardNotRestored,

    /// <summary>A paste landed and the clipboard was left alone because something wrote to it after the paste did; that newer write was not undone.</summary>
    TextDeliveryClipboardRestoreDeclined,
    DictationCancelled,
    DictationSessionFailed,
    DictationSessionRecovered,
    RecoveryTextSaved,
    RecoveryTextCleared,
    RecoveryTextUnavailable,
    ResourcePressureDetected,
    SystemSuspending,
    SystemResumed,
    SessionLocked,
    SessionUnlocked,

    /// <summary>Windows is shutting down, restarting, or logging the user off.</summary>
    SystemSessionEnding,
    AudioDevicesChanged,
    LivePreviewStarted,
    LivePreviewUpdated,
    LivePreviewStopped,
    LivePreviewFailed,
    /// <summary>The preview worker was still starting when the dictation ended; nothing was shown.</summary>
    LivePreviewStartupCancelled,

    /// <summary>The preview's worker refused its stop at the release and was ended by force, its exit seen, before the final transcription.</summary>
    LivePreviewAborted,
    RuntimeSelectionObserved,
    DiagnosticsExported,
    DiagnosticsExportFailed,

    TelemetryConsentEnabled,
    TelemetryConsentDisabled,
    /// <summary>
    /// One dictation, from the moment the user stopped speaking to the moment their text existed
    /// somewhere they could use it. Its ElapsedMilliseconds is the ONLY number that answers "how
    /// long did I wait".
    /// </summary>
    /// <remarks>
    /// Every stage already logged its own elapsed time and none of them answered that question.
    /// Four numbers in four lines cannot be added up afterwards: nothing says which dictation each
    /// belongs to, and a sum silently reports zero for everything BETWEEN the stages, which is
    /// where an unexplained wait would hide. This is measured by one stopwatch spanning the path.
    /// </remarks>
    /// <summary>
    /// Quick Add ran and the app had nothing selected.
    /// </summary>
    /// <remarks>
    /// Split from QuickAddPrepared because the two shared one event and the log could not answer
    /// the only question a support case asks: did the user get their word. The MESSAGE distinguished
    /// them from the first version; the log did not, which is the half nobody sees until they need
    /// it. Found by measuring the log rather than the screen.
    /// </remarks>
    QuickAddSelectionEmpty,

    /// <summary>
    /// Quick Add declined to borrow the clipboard, because the app was busy.
    /// </summary>
    /// <remarks>
    /// Distinct from QuickAddPrepared with nothing found. A refusal is a DECISION and an empty
    /// selection is a FACT about the other app, and they have different fixes - one is "wait a
    /// moment", the other is "select something". A single event for both would make them
    /// indistinguishable in the one place anyone would look afterwards.
    /// </remarks>
    QuickAddRefused,

    /// <summary>
    /// A polish result was refused as nonsense and the cleaned transcript was kept instead.
    /// </summary>
    /// <remarks>
    /// Distinct from the polish FAILING. A refused result is one the model returned confidently,
    /// so without this event it is indistinguishable in the log from polish that ran and chose to
    /// change nothing - and those want opposite responses.
    /// </remarks>
    PolishOutputRefused,

    /// <summary>
    /// A release used text recognised while the user was still speaking, and transcribed only the
    /// tail.
    /// </summary>
    /// <remarks>
    /// The event that says streaming actually PAID. Segments being committed says the loop ran;
    /// only this says the release was shorter for it, and the two can differ - every commit can
    /// succeed and the head start still be refused at the last check.
    /// </remarks>
    StreamingHeadStartUsed,

    /// <summary>A stretch of a running recording was transcribed before the user finished.</summary>
    StreamingSegmentCommitted,

    /// <summary>
    /// Streaming gave up its head start, and the release will transcribe the whole recording.
    /// </summary>
    /// <remarks>
    /// Never a user-visible failure - the dictation completes exactly as it did before streaming
    /// existed. It is logged because a run of these is the difference between a feature that is
    /// helping and one that is silently costing the machine work for nothing.
    /// </remarks>
    StreamingAbandoned,

    /// <summary>The watcher ended a recording because the speaker had stopped.</summary>
    AutoStopTriggered,
    DictationCompleted,

    /// <summary>A speech-model download began, from the bundled manifest.</summary>
    ModelDeliveryStarted,

    /// <summary>Every file arrived, matched its published hash, and the model was activated.</summary>
    ModelDeliveryCompleted,

    /// <summary>The download stopped short; the category says whether the network, the disk, or the manifest was the reason.</summary>
    ModelDeliveryFailed,

    // PASTE AND COPY LAST DICTATION (#206): one event per outcome, the same closed set as
    // LastDictationOutcome, so a reader can tell every ending apart without the words.

    /// <summary>Paste last dictation wrote the words into the window the person was in.</summary>
    LastDictationPasted,

    /// <summary>Copy last dictation put the words on the clipboard.</summary>
    LastDictationCopied,

    /// <summary>The target refused the paste and the clipboard caught the words; route and reason ride on the entry.</summary>
    LastDictationKeptOnClipboard,

    /// <summary>Nothing could be reused: history empty or off, or only a take the person cancelled.</summary>
    LastDictationNothingToReuse,

    /// <summary>Declined: a dictation was recording or being delivered, and owns the clipboard next.</summary>
    LastDictationDeclinedDictationInProgress,

    /// <summary>Declined: another reuse was still running.</summary>
    LastDictationDeclinedBusy,

    /// <summary>Declined: no window to paste into, or it had gone.</summary>
    LastDictationDeclinedNoTarget,

    /// <summary>Declined: the window in front was EnviousWispr's own.</summary>
    LastDictationDeclinedOwnWindow,

    /// <summary>The delivery wrote nothing and the clipboard did not catch the words.</summary>
    LastDictationReuseFailed,

    /// <summary>A last-dictation shortcut could not listen: it clashes, is invalid, or another app holds it. The rest did.</summary>
    LastDictationShortcutUnavailable,

    // ESCAPE RECOVERY UNDO ON HOME AND PASTE IN HISTORY: one event per outcome of SavedDictationPasteOutcome,
    // the two that put words somewhere named by action, so a reader can count restores without the words.

    /// <summary>Undo put an Escape Recovery's words back into the window and field the take was aimed at.</summary>
    EscapeRecoveryUndoPasted,

    /// <summary>Undo could not paste into the take's own field, so the words went to the clipboard instead.</summary>
    EscapeRecoveryUndoKeptOnClipboard,

    /// <summary>History's Paste wrote the entry's words into the window the person was in.</summary>
    HistoryEntryPasted,

    /// <summary>History's Paste was refused by the target and the clipboard caught the words.</summary>
    HistoryEntryKeptOnClipboard,

    /// <summary>An existing history entry was repolished with an updated text.</summary>
    HistoryEntryRepolished,

    /// <summary>Repolish was requested for a history entry but could not complete.</summary>
    HistoryEntryRepolishRefused,

    /// <summary>Undo was pressed with no offer standing: already used, or its copy on Home had moved on.</summary>
    SavedDictationUndoNotOffered,

    /// <summary>The entry was deleted or had expired by the press; nothing was pasted.</summary>
    SavedDictationNoLongerAvailable,

    /// <summary>Declined: a dictation was recording or being delivered, and owns the clipboard next.</summary>
    SavedDictationDeclinedDictationInProgress,

    /// <summary>Declined: another saved-dictation paste was still running, or something else held the session.</summary>
    SavedDictationDeclinedBusy,

    /// <summary>Declined: no window to paste into, or it had gone.</summary>
    SavedDictationDeclinedNoTarget,

    /// <summary>The write was issued and could not be confirmed, or the commit threw; the words may be in the field.</summary>
    SavedDictationMayHavePasted,

    /// <summary>The delivery wrote nothing and the clipboard did not catch the words.</summary>
    SavedDictationPasteFailed,

    // TRANSCRIBE A FILE (#211): what happened to a file, never which file or what it said.

    /// <summary>A file transcription began.</summary>
    FileTranscriptionStarted,

    /// <summary>Every piece of the file was transcribed.</summary>
    FileTranscriptionCompleted,

    /// <summary>The file held no speech.</summary>
    FileTranscriptionEmpty,

    /// <summary>The person stopped it; the words so far were kept.</summary>
    FileTranscriptionCancelled,

    /// <summary>The file could not be read as audio, or a piece failed; any words so far were kept.</summary>
    FileTranscriptionFailed,

    /// <summary>A file was not started: a dictation or an update had the session.</summary>
    FileTranscriptionRefused,

    /// <summary>The second speech engine a file run started did not close cleanly. The run's words were kept.</summary>
    FileSpeechEngineCloseFailed,

    // OLLAMA MODELS (#213): what happened to a download or a removal - never which model, never where.

    /// <summary>A model download began.</summary>
    OllamaModelDownloadStarted,

    /// <summary>Ollama said the download succeeded.</summary>
    OllamaModelDownloaded,

    /// <summary>The person stopped a download.</summary>
    OllamaModelDownloadStopped,

    /// <summary>A download ended without success; the error code says how.</summary>
    OllamaModelDownloadFailed,

    /// <summary>A model was removed, or was already gone.</summary>
    OllamaModelRemoved,

    /// <summary>A removal was refused or went unanswered.</summary>
    OllamaModelRemoveFailed,

    // DELETE ALL ENVIOUSWISPR DATA (#42): whether it could run and whether it finished - never a path or a name.

    /// <summary>The deletion was refused: a dictation, a file or an update had the session, or the data folder is a link, a file or a drive root and was left alone.</summary>
    DataDeletionRefused,

    /// <summary>At launch: the last deletion left entries in the data folder, or keys in Credential Manager.</summary>
    DataDeletionIncomplete,

    UnhandledFailure,

    /// <summary>A snippet import attempt ended; the counts ride in <see cref="AppLogEntry.SnippetImport"/>.</summary>
    SnippetsImported,

    /// <summary>A word import from another app ended; the counts ride in <see cref="AppLogEntry.WordImport"/>.</summary>
    WordsImportedFromApp,

    /// <summary>
    /// The launch sweep could not remove a private copy an earlier import from another app left in the temp folder
    /// (a scanner or indexer still held it). A fixed category only: never a path, a file name or a word.
    /// </summary>
    AppImportCopyLeftBehind,

    /// <summary>Raw ASR transcription finished safely but returned no recognized speech.</summary>
    DictationTranscriptionEmpty,

    /// <summary>Deterministic post-processing completed with no remaining speech (e.g. all filler words or empty raw text).</summary>
    DeterministicProcessingEmpty,

    /// <summary>A streaming audio segment was processed while the user spoke, but returned no recognized speech.</summary>
    StreamingSegmentEmpty,

    /// <summary>Final tail or whole-recording transcription failed after streaming had already committed recognized speech; the committed head start was preserved instead of losing the dictation.</summary>
    StreamingHeadStartPreserved,

    /// <summary>A recording push/release audio cue failed to initialize or play on the output device.</summary>
    RecordingSoundCueFailed,

    /// <summary>Post-paste UI Automation inspection observed the inserted text in the target control.</summary>
    TextDeliveryArrivalConfirmed,

    /// <summary>Post-paste UI Automation inspection read the target control after the settle wait without observing the inserted text yet.</summary>
    TextDeliveryArrivalNotObserved,

    /// <summary>Post-paste UI Automation inspection could not read the target control after paste (normal for terminals and custom canvases).</summary>
    TextDeliveryArrivalUnreadable,

    /// <summary>Self-Learning Dictionary skipped observing a paste (toggle off, active watch, destination mismatch, elevated target, or terminal).</summary>
    LearnSkipped,

    /// <summary>Self-Learning Dictionary ended an edit observation session (settled, focus changed, emptied, ceiling, or next dictation).</summary>
    LearnObservationEnded,

    /// <summary>Self-Learning Dictionary finished judging edited word spans (counts-only, never user text).</summary>
    LearnJudged,

    /// <summary>Self-Learning Dictionary automatically saved a learned word or alias.</summary>
    LearnAdded,

    /// <summary>The floating Undo pill for a learned word was displayed to the user.</summary>
    LearnUndoShown,

    /// <summary>User pressed Undo on the learned-word pill and the change was reverted.</summary>
    LearnUndone,

    /// <summary>User rejected a learned correction via Undo or Dictionary removal, updating learn memory.</summary>
    LearnRefusedByUser,

    /// <summary>Self-Learning Dictionary suppressed a candidate because its pair reached the 2-strike block in learn memory.</summary>
    LearnBlockedSeen,

    /// <summary>Saving a learned correction to settings failed safely.</summary>
    LearnSaveFailed,

    /// <summary>User cleared all remembered refusals and blocks from learning memory.</summary>
    LearnMemoryForgotten,

    /// <summary>Runtime contextual checker evaluated flagged learned-word aliases before delivery (counts/timing only, never user text).</summary>
    LearnedWordChecked,

    /// <summary>Smart insertion and continuation casing evaluated a seam (closed enum disposition only, never user words or surrounding context).</summary>
    TextDeliveryCaseEvaluated,

    /// <summary>Captured endpoint reported Windows AudioEndpointVolume mute active during silent-microphone handling.</summary>
    AudioDeviceMuted,

    /// <summary>Recorded and applied a temporary hold on other playing audio while dictation is active (count and mode only; never session names or titles).</summary>
    OtherAudioHoldApplied,

    /// <summary>Cleanly restored temporary volume, mute, or media playback holds after dictation ended.</summary>
    OtherAudioHoldRestored,

    /// <summary>Replayed and cleared one or more orphaned audio hold journals during startup crash recovery.</summary>
    OtherAudioHoldReplayRecovered,

    /// <summary>Failed to persist, apply, or restore an audio hold; handled safely without blocking dictation.</summary>
    OtherAudioHoldFailed,

    /// <summary>Google Voice caller inspection completed for an active call recording (boolean read outcome only, never caller names or phone numbers).</summary>
    MeetingCallerObserved,

    /// <summary>What the reader of a call page found during a meeting changed: whether it can read the people on it. Never a name.</summary>
    MeetingCallPageObserved,

    /// <summary>A call page could not be read; after three in a row the rest of the meeting goes unread.</summary>
    MeetingCallPageFailed,

    /// <summary>In-session ASR salvage froze captured audio and began worker recovery or fallback redecode.</summary>
    AsrSalvageStarted,

    /// <summary>In-session ASR salvage recovered the active worker and decoded the frozen audio snapshot.</summary>
    AsrSalvageRecovered,

    /// <summary>In-session ASR salvage fell back to the CPU or fallback engine to decode the frozen audio snapshot.</summary>
    AsrSalvageFallbackUsed,

    /// <summary>In-session ASR salvage aborted cleanly when the user cancelled or escaped without pasting.</summary>
    AsrSalvageCancelled,

    /// <summary>In-session ASR salvage exhausted active recovery and fallback engines; recovery state remained safe.</summary>
    AsrSalvageFailed,

    /// <summary>How one take ended: its outcome, and the reason code when something went wrong (#498). Local only.</summary>
    DictationEnded,

    /// <summary>How long a release was waited on when the take did not end in a paste or a copy. Local only.</summary>
    DictationFinalizationWait,

    /// <summary>A polish warm-up was asked for while the app was busy and will run when it is idle.</summary>
    PolishRuntimeDeferred,

    /// <summary>The app closed before a deferred polish warm-up could run.</summary>
    PolishRuntimeSkipped,

    /// <summary>Post-paste inspection got no answer from the field in time.</summary>
    TextDeliveryArrivalTimedOut,

    /// <summary>The pasted-into window did not answer; the dictation was left on the clipboard.</summary>
    TextDeliveryTargetNotResponding,

    /// <summary>The launch's window went on screen with its first frame drawn, or the wait for that frame ended.</summary>
    WindowShown,

    /// <summary>A speech model stopped early (a stuck repeat or a full output) and what it had was delivered. Local only.</summary>
    TranscriptionCutShort,

    /// <summary>A graphics card turned a known clip into the wrong words, so the processor is used. Local only.</summary>
    GraphicsCheckWrongWords,

    /// <summary>A graphics card took too long over a known clip, so the processor is used. Local only.</summary>
    GraphicsCheckTooSlow,

    /// <summary>A graphics card could not run a known clip at all, so the processor is used. Local only.</summary>
    GraphicsCheckFailed,

    /// <summary>An earlier run started the graphics card check and never ended it, so the processor is used.</summary>
    GraphicsCheckUnfinished,

    /// <summary>What the app keeps on the graphics card no longer fits beside other programs. Local only.</summary>
    GraphicsMemoryShort,

    /// <summary>The card is short on memory and the processor is faster here, so speech moved to it. Local only.</summary>
    GraphicsMemoryMovedToProcessor,

    /// <summary>The card has room again. Local only.</summary>
    GraphicsMemoryFreed,

    /// <summary>The card's free memory could not be read, so nothing is done about it. Local only.</summary>
    GraphicsMemoryUnreadable,

    /// <summary>Acting on the card's memory failed; speech stays where it is. Local only.</summary>
    GraphicsMemoryCheckFailed,

    /// <summary>The speech check heard nobody in a recording, so no engine ran and nothing was typed. Local only.</summary>
    SpeechCheckHeardNothing,

    /// <summary>The speech check could not be loaded; recordings go to the engine unchecked. Local only.</summary>
    SpeechCheckUnavailable,

    /// <summary>A paste found keys held and waited for them: how long, in milliseconds (#499). Local only.</summary>
    TextDeliveryWaitedForKeys,

    /// <summary>Files of the retired NVIDIA add-on were deleted: how long it took, in milliseconds (#547). Local only.</summary>
    RetiredRuntimeRemoved,

    /// <summary>Some of the retired add-on's files stayed; the next start tries again. Local only.</summary>
    RetiredRuntimeRemovalIncomplete,

    /// <summary>The quiet last piece of a dictation held no clear voice, so no engine ran on it; the earlier words were typed. Local only.</summary>
    SpeechCheckLeftOutQuietEnding,

    /// <summary>A dictation could not be written to History; the error code says why.</summary>
    HistorySaveFailed,

    /// <summary>Windows would not leave a call card out of screen captures; SystemError says why. Once a run (#707).</summary>
    OverlayCaptureExclusionRefused,

    /// <summary>The window a take started in was read: how long, and whether a text box was found. No text. Local only.</summary>
    ScreenReadFinished,

    /// <summary>Reading the window failed; the dictation goes on without it. Local only.</summary>
    ScreenReadFailed,

    /// <summary>The dictionary model could not be loaded; the plain rules decide for this run. Local only.</summary>
    DictionaryCheckUnavailable,

    /// <summary>A paste looked for names on screen: how long, and whether it changed any. No names. Local only.</summary>
    ScreenNamesFinished,

    /// <summary>The name model could not be loaded; only the sure names change for this run. Local only.</summary>
    ScreenNameCheckUnavailable,

    /// <summary>The code-name model could not be loaded; only the sure code names change for this run. Local only.</summary>
    CodeNameCheckUnavailable,

    /// <summary>The pointer moved and the mouse side-button hook saw nothing, so it was put in again (#835). Once until it is seen. Local only.</summary>
    MouseButtonHookRenewed,

    /// <summary>Auto-stop could not use the voice model, so loudness alone decides for this recording (#839). Local only.</summary>
    AutoStopVoiceModelUnavailable,

    /// <summary>A meeting summary the app wrote by itself met an unexpected error; only its kind is kept (#904). Local only.</summary>
    MeetingAutoSummaryFailed,
}
