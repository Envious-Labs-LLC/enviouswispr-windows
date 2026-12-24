# Production WinUI journey UAT

This harness proves the production shell-to-worker-to-delivery path with controlled public input. It launches
the real WinUI app with an isolated profile, requires exactly one owned final-ASR worker, focuses the native
WinForms delivery target, and signals a strictly allowlisted in-app journey. The app accepts only the four
journey fixtures selected from the reviewed Whisper fixture manifest by SHA-256.

The journey uses the same push-to-talk session controller, final transcription worker, deterministic text
pipeline, recovery handling, context capture, and delivery adapter as a normal launch. Only audio capture and
the physical key transition are substituted: the reviewed fixture implements `IAudioCapture`, and named events
request press and release. Those hooks require `ENVIOUSWISPR_UAT_JOURNEY=public-fixture-v1`, reviewed fixture
bytes, isolated event names, and an isolated credential suffix. A normal launch still creates WASAPI capture.

Build the production app, delivery target, and harness, then run on an interactive configured Windows machine:

```powershell
pwsh -NoProfile -File .\scripts\validate.ps1
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj -c Release
```

The default path uses the reviewed French fixture with Whisper. Add `--english-parakeet` to run the same
deterministic production journey with the pinned English fixture and Parakeet:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet
```

Either deterministic success path can identify and exercise an exact installed candidate instead of the
repository build. Exit the normally running candidate first and supply its fully qualified executable path.
The harness requires the candidate's companion runtime worker, emits ProductVersion, executable SHA-256, and
the bounded source label `ExplicitCandidateExecutable`, but never emits the supplied path:

```powershell
$installedApp = Join-Path $env:LOCALAPPDATA `
  'EnviousLabs.EnviousWispr.Founder\current\EnviousWispr.App.exe'
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --app-executable $installedApp
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --app-executable $installedApp
```

These runs still substitute reviewed fixture capture and named press/release events. They prove the exact
installed shell, worker, ASR, deterministic pipeline, and controlled native delivery; they do not replace the
physical global-hotkey and microphone journey below.

The English fixture can also exercise an isolated deterministic settings profile. The enabled profile adds a
reviewed custom-word entry whose replacement must then pass through filler removal, spoken emoji, and spoken
punctuation before the controlled target accepts it. The disabled profile keeps the same custom-word entry but
turns all four user switches off and requires the original recognized word to survive. The result reports only
the profile name and enabled boolean, never transcript or target content:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --deterministic-profile enabled `
  --app-executable $installedApp
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --deterministic-profile disabled `
  --app-executable $installedApp
```

Deterministic-profile UAT is intentionally isolated from polish, Live Preview, live microphone, Escape Recovery,
and fault injection so a passing transformation has one unambiguous settings and stage-order contract.

The same reviewed-fixture success journey can require healthy local AI polish. These modes wait for provider
readiness, require `PolishStarted` and `PolishCompleted` from the selected provider, reject degraded fallback,
and verify native delivery plus exact owned-process cleanup. They never emit the supplied EG-1 paths or the
selected Ollama model ID:

```powershell
$founderData = Join-Path $env:LOCALAPPDATA 'Envious Labs\EnviousWispr-Founder'
$egOneServer = Join-Path $founderData 'runtime\llama.cpp\llama-server.exe'
$egOneModel = Join-Path $founderData 'models\eg-1\active.gguf'
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --polish eg-1 `
  --eg1-server $egOneServer --eg1-model $egOneModel --app-executable $installedApp

dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --polish ollama `
  --ollama-endpoint http://localhost:11434 --ollama-model <installed-local-model> `
  --app-executable $installedApp
```

EG-1 requires an existing local GGUF and app-owned `llama-server.exe`. Ollama requires an already running
loopback daemon and installed local chat model; the harness never installs or pulls one. Local-polish UAT is
kept separate from Live Preview, live-microphone, Escape Recovery, and fault-injection modes so one result has
one unambiguous resource and fallback contract.

By default `--polish eg-1` uses the delivered model: it copies the installed `eg-1-mini` store folder into the
isolated profile, selects it there, and sets no override; the real folder is only read. `--eg1-store <model folder>`
picks another installed model (for example `...\models\eg-1`). `--eg1-model <file.gguf>` hands the app a file
through an override, which skips the search a user's launch runs, so it proves nothing about startup or model
selection.

`--first-take` dictates as soon as the hotkey is ready instead of waiting for the polish engine.
`--theme light|dark` sets the profile's theme, for pictures; it applies with `--eg1-store`.

The same exact installed journey can prove safe cloud composition without using a real credential or making a
billable request. OpenAI, Anthropic, and Gemini modes always use the harness's unique isolated Credential Manager
suffix, require `PolishStarted` followed by provider-tagged `PolishDegraded/PolishCredentialMissing`, reject a
false completion, and require deterministic text to continue through native delivery and clean process teardown:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --polish openai --app-executable $installedApp
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --polish anthropic --app-executable $installedApp
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --polish gemini --app-executable $installedApp
```

These are credential-fallback tests, not real-provider quality or billing acceptance. Real generation remains
available only through the separate explicit-consent cloud UAT with a founder-supplied key.

Add `--escape-recovery` to exercise the same production pipeline while cancelling with Escape Recovery
enabled. That mode requires transcription and deterministic processing to finish, requires a 24-hour recovery
entry in History, and proves that no text reaches the controlled target:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --escape-recovery
```

Add `--escape-action undo` or `--escape-action paste` to press, after that take, Home's one-shot Undo or
History's Paste selected with a real pointer in the app's own window. The harness puts the controlled target
in front first (the app the person was in), moves it clear of the button, and clicks; the words must then
arrive in the target, the log must carry `EscapeRecoveryUndoPasted` or `HistoryEntryPasted` exactly once, the
History entry must still be the 24-hour Escape Recovery, and Home's copy and its Undo must be gone. The app
stays open for the press through the journey's exit event and leaves once the harness sets it:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --escape-recovery --escape-action undo
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --escape-recovery --escape-action paste
```

Three mutually exclusive failure journeys exercise the required native fail-safe paths:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --failure microphone-unavailable
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --failure worker-startup
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --failure target-unavailable
```

The microphone mode injects a strongly allowlisted `AccessDenied` capture result and drives the installed global
hook through the normal session controller. The worker mode launches an isolated copy of the production payload
with only the owned worker executable omitted. The target mode closes the controlled edit window after recording
starts and requires clipboard-only refusal rather than unintended delivery. It snapshots every supported
clipboard format before that test, refuses to proceed when a format cannot be cloned safely, and restores the
original clipboard during cleanup. None of these modes changes the normal app path or records content.

The separate live-audio mode keeps the production WASAPI capture and global hook. It synthesizes F8 edges,
plays the reviewed public French MINDS-14 fixture through the default speakers, and requires the known word
`adresse` to travel back through the default capture device and appear in the controlled target. The harness
verifies the fixture's reviewed SHA-256 before playback:

Playback applies a bounded 2x in-memory gain with clipping protection and plays the fixture twice with a short
silence gap so a webcam microphone can hear the quiet mu-law source; no converted or amplified audio is written
to disk. Use `--acoustic-gain 1` through `--acoustic-gain 8` to override the in-memory fixture gain when measuring
another machine.

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --live-microphone
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --live-microphone
```

For a clearer source than the quiet call-center fixture, the English Parakeet path can speak a fixed public
sentence through Windows speech synthesis. The phrase is created in memory and is never written to disk:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --live-microphone --synthesized-acoustic
```

This mode is audible. Before the app journey, it runs the same stimulus once through the production WASAPI
capture implementation and reports only content-free coupling measurements: start/outcome/error, duration,
level-event count, peak, average level RMS, and captured RMS. Samples remain in memory only for the measurement
and are discarded. The actual journey records only while F8 is held, never persists audio, uses an isolated
profile, and stores only a temporary phrase-match boolean and character count before cleanup. It refuses to run
while an unowned EnviousWispr or controlled-target process exists.

### Silent acoustic journeys over a virtual cable

Add `--virtual-cable` to either live-microphone command to run the same production capture and hook without
using the speakers or the real microphone. It needs VB-Audio's free VB-CABLE driver installed: the fixture
plays to the cable's playback endpoint (`CABLE Input`) and the isolated journey profile is the default profile
plus one line naming the cable's recording endpoint (`CABLE Output`) as its preferred microphone, so the app
records exactly what was played, through the same WASAPI path a real microphone takes, with no room, echo
suppression or webcam in between. The harness opens both endpoints explicitly and never changes the machine's
default devices (the app's own device picker still reads which one is the default, as it always does).

Four things are staging, not product, and make the run INSTRUMENT INVALID (exit 3): either endpoint missing or
duplicated (Windows allows two endpoints to share a name, so exactly one of each is required); Windows "Listen
to this device" enabled on `CABLE Output`, which would forward the cable to a playback device and make the run
audible; the preflight fixture not coming back through the cable (not started, not completed, or a peak below
0.05); and the app's own log showing it fell back to the default microphone because the cable failed to open
when the key went down. The last check is what keeps the label honest: the product deliberately falls back to
the default microphone when a preferred one is unavailable, and in this mode "default" is the founder's real
one, so a run in which that happened is refused after the fact rather than reported as silent. It cannot
combine with `--synthesized-acoustic` (Windows speech synthesis plays to the default device) or
`--manual-microphone`.

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --live-microphone --virtual-cable
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --live-microphone --virtual-cable
```

The result carries `audioRoute` (`VirtualCable: CABLE Input ... -> CABLE Output ...`, or `MachineDefaultEndpoints`
for the audible mode, which names the routing asked for, not what is physically wired to it) and an `inputKind`
that says `VirtualCable`, so a silent pass can never be read as an acoustic one. The VB-CABLE installer can make
the cable the default playback or recording device; check both in Windows sound settings after installing it,
once, before trusting the speakers or the microphone again. Other monitoring or repeater software that forwards
the cable to a playback device is outside what the harness can see.

The remaining physical acceptance path is a separate guided mode. Exit any normally installed EnviousWispr
instance first, run the command below, keep the controlled target focused, and follow the fixed public instruction
shown in that window. The person must physically hold F8, speak the displayed sentence into the microphone, and
release F8. This mode does not synthesize key edges or play audio through the speakers:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --manual-microphone
```

The guided mode can also validate an exact installed founder candidate. Supply a fully qualified
`EnviousWispr.App.exe` path; the harness never emits that path:

```powershell
$installedApp = Join-Path $env:LOCALAPPDATA `
  'EnviousLabs.EnviousWispr.Founder\current\EnviousWispr.App.exe'
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --manual-microphone --app-executable $installedApp
```

Add `--live-preview` to `--synthetic-hotkey --quick-tap` to ask what a key-up does to a preview worker that is
still starting: the run passes only when the app records `LivePreviewStartupCancelled` - the release reached the
capture and the startup was cancelled rather than waited for - and leaves no runtime worker behind. A run where the
worker answered first is INSTRUMENT INVALID and asks to be re-run. Live Preview is refused with any other
synthetic-hotkey take. Every journey now also refuses to pass if the app exits leaving any runtime worker it started
still running (`strayWorkerCount`), whichever take started it.

Add `--live-preview` to the same command when the gitignored small preview model is installed. The isolated
profile has no `runtime/cuda`. Whisper - the preview and the final engine alike - takes the card only when its own
three CUDA files (cuBLAS, cuBLASLt, the CUDA runtime; not Parakeet's twelve) are in one of the places the probe
looks: `ENVIOUSWISPR_CUDA_RUNTIME_DIR`, the app's folder, its `runtimes/cuda/win-x64` folder, or PATH. Otherwise
the app checks the card through Vulkan and uses it if it passes, and the processor if not (#521); set the
variable to exercise CUDA. The result's
`provider` field is the HARNESS's own selection, made with every channel's `runtime/cuda` in view, not the app's
(#163). The guided mode
passes only when the real global hook starts and stops recording, production WASAPI captures the spoken phrase,
the real worker and deterministic pipeline complete, the known public word appears in the native edit target,
the app exits cleanly, and no owned worker remains. It retains the same content-free boolean, character-count,
stage, runtime, and cleanup evidence as the automated journey; it does not retain audio or transcript text.

The default path requires the gitignored `models/whisper-large-v3-turbo` pack; the English path requires
`models/parakeet-tdt-0.6b-v3`. The result is one content-free JSON object with
shell/worker/journey/target/cleanup booleans and typed Windows, architecture, engine, provider, model-pack,
fixture, delivery-target, ProductVersion, and executable SHA-256 fields. The temporary target observation records
only whether the known public
phrase appeared and the character count, then the harness deletes it with the isolated profile.

The default mode is real production pipeline proof, but not microphone or global-registration proof. The live
mode adds production WASAPI, the installed global hook, and an acoustic speaker-to-microphone path (without
`--virtual-cable`; with it, the path is the cable), but its key edges and playback source are still synthetic. On the current webcam-microphone hardware, both the reviewed
fixture and Windows-synthesized sentence were detected by the content-free probe but failed their lexical gates;
speaker echo suppression is the likely boundary. The `--manual-microphone` mode makes the remaining requirement
directly runnable, but it is not evidence until a person completes it successfully on the exact candidate build.

Add `--language-change` to the default Whisper journey to prove that a language chosen in the running app
reaches the next take without a relaunch. The app starts on Automatic with no launch-time language override;
the harness opens the Transcription page through UI Automation, picks French in the Whisper language picker,
presses Save settings, requires `settings.json` to record French, and only then signals the take. The run passes
only when the take's `DictationTranscriptionCompleted` line says `recognitionLanguage` French. Add
`--live-preview` as well to require every `LivePreviewUpdated` line to say French too. The result carries
`takeRecognitionLanguages` and `previewRecognitionLanguages`:

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --language-change
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --language-change --live-preview
```

## Synthetic hotkey: the installed global hook, without a sound

`--synthetic-hotkey` is the take that starts the way a finger starts it. The reviewed fixture is still the
microphone, so nothing plays through the speakers, but the harness never signals the START event: it resolves
the recording key the app is actually listening for, injects that key through `SendInput`, and the app's
installed `WH_KEYBOARD_LL` hook - the same single route every real press takes - starts and stops the take.

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --synthetic-hotkey
```

Every verdict is read from `app.jsonl` and the controlled target, never from the injector. The control has
both halves: `HotkeyReady` must be logged before anything is pressed; a two-second quiet window must show
`DictationRecordingStarted` ABSENT; the press must make it PRESENT within three seconds; and the observed
press-to-recording latency must fit comfortably inside the quiet window, or the run refuses to count the
absence. The result adds a content-free `syntheticHotkey` object: the virtual key, how long it was held, the
quiet window, the press-to-recording latency, and whether the target observed the phrase.

Key-driven journeys write an isolated profile with F8 before launching the app.
The resolver uses the app's parser and key map. Without a settings file it reads
DictationPreferences.Default.PushToTalkGesture, currently Ctrl+Win, which this
injector refuses as undrivable. Malformed profiles and unsupported bindings are
also refused as instrument failures. Chords and modifier taps are refused as a declared
boundary - their gesture completes on a 40 ms poll that an instant synthetic press can fall between - and
that refusal says so rather than reporting a flaky hotkey.

**Exit codes.** `0` is a pass. `2` is `JOURNEY EXPECTATION NOT MET`: the app did not do what the journey
required. `3` is `INSTRUMENT INVALID`: the harness could not stage or trust the run - a key it would not
guess, a payload that failed its own precondition, a control window that meant nothing - and **nothing in a
code-3 run is evidence about the product.** A runner must never average it into a pass rate. An unrecognised
argument is also code 3: the harness matches flags exactly, so a mistyped or joined flag would otherwise select
the default journey and report it green in place of the one requested - which is exactly what happened on
2026-09-05 when a wrapper passed `--english-parakeet,--synthetic-hotkey` as one token. Read the result's
`inputKind` against what you asked for; the harness now refuses before it can happen.

Running from a git worktree: the model packs are not in git, so bring them in as **hard links or real files,
never symlinks** - .NET reports `FileInfo.Length` of 0 for a symlink, so the Parakeet `Int8Complete` probe
correctly refuses a pack made of them ("the gitignored Parakeet quantized model is required"). Measured
2026-09-05: the same file read 0 bytes as a symlink and 652,183,999 as a hard link.

This mode cannot be combined with live or manual microphone, Live Preview, the head start, Escape Recovery, or
failure injection, each of which owns the trigger or the hold differently. It refuses to run while an unowned
EnviousWispr instance exists, because a second low-level hook would also receive the injected key and start a
real take. It proves the installed hook and the real key path; it still does not prove the microphone.

Add `--onboarding-practice` to aim the same take at the first-run practice box instead of the controlled target.
The profile is a first run's (setup not done, F8 pinned); the harness walks the setup screens through UI
Automation the way a person does - Get Started, the permission screen once the speech-model gate opens, GET
STARTED! - requires FINISH SETUP to be unavailable before any take, presses the key, and takes its verdict from
`TextDeliveryCompleted` in the log, the practice box's own contents read back through UI Automation, and the
stored completion flag after it presses FINISH SETUP. The controlled target is started without taking focus and
must receive nothing. No delivery route is reported for the box: the route is read from the controlled target's
message counts, which this run does not aim at.

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --synthetic-hotkey --onboarding-practice
```

## Quick Add: the synthetic Copy, the clipboard, and the word it brings back

`--quick-add` drives Add-a-word (Quick Add) on the real app for a target that publishes no selection, the case
where Quick Add must fall back to a synthetic Copy. The controlled target runs in `quick-add-copy` mode: a
surface with no text for UI Automation, so the app's selection policy can only choose the synthetic Copy, which
answers each Copy it receives with the next public made-up word from `--copy-answers` and counts every Copy in its
result file. The profile is onboarded and pins the Add-a-word key to F9, a single key the injector can drive; the
harness presses it through the installed hook, twice:

1. over a **sentinel** placed on the clipboard first;
2. over an **empty** clipboard, because a restore that writes something back over nothing would pass a sentinel
   check (validation-discipline: every save-and-restore harness tests an empty original).

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --quick-add
```

Each round's verdict is read from things the harness did not write: the round's Quick Add outcome in `app.jsonl`
(`QuickAddPrepared`, not `QuickAddSelectionEmpty` or `QuickAddRefused`), the target's own count of the Copies it
answered (so the word came through the synthetic Copy, not a direct read), the Dictionary page's "When I say"
field read through UI Automation, and the clipboard after the app logged the outcome: the sentinel back, or
nothing at all. Quick Add fills that page and stops; the word is stored only when "Add word" is pressed, so the
harness presses it and reads the word back from the isolated profile's `settings.json` (`UserData.CustomWords`).
The person's own clipboard is snapshotted before the run and put back after it, whatever the verdict. The result
carries a `quickAdd` object per round, including `TargetCopyWriteMilliseconds`, how long the target's own
clipboard write took: a write that took hundreds of milliseconds was held up by the app, not the target.

This mode needs `--english-parakeet` (the runtime must become ready) and nothing else.

## Packaged MSIX identity and unvirtualized storage assertions

Add `--packaged` to run against the registered MSIX package matching `Package.appxmanifest` (or an explicit
registered layout via `--app-executable`). In `--packaged` mode the harness:

1. Verifies the package layout's `AppxManifest.xml` matches `Package.appxmanifest` (`Identity Name`, `Publisher`,
   `Version`), declares `<desktop:StartupTask TaskId="EnviousWisprStartup" Enabled="false"`, declares the
   `unvirtualizedResources` exclusion for `$(KnownFolder:LocalAppData)\Envious Labs\EnviousWispr`, and bundles
   `runtime\llama-server.exe`.
2. Places the isolated journey profile under `%LocalAppData%\Envious Labs\EnviousWispr\EnviousWispr-AppJourney-PackagedUat-<runId>`
   and removes only that subdirectory on exit (never touching existing user files).
3. Queries Windows AppModel (`GetPackageFullName` / `GetPackageFamilyName`) on the running `EnviousWispr.App.exe`
   and child worker process handles (`EnviousWispr.RuntimeWorker.exe` and `llama-server.exe`), requiring matching MSIX package identity.
4. Requires diagnostics and run-state files to exist physically in the excluded `LocalAppData` path with zero
   redirected shadow directory under `%LocalAppData%\Packages\<PackageFamilyName>\LocalCache`.

Add `--clean-user` with `--packaged --english-parakeet` in a separate clean Windows account or VM (with no existing
EnviousWispr user files or cached models under `%LocalAppData%\Envious Labs\EnviousWispr`) to run without pre-seeding
`settings.json` and without `ENVIOUSWISPR_DATA_DIRECTORY`, `ENVIOUSWISPR_MODEL_DIRECTORY`,
`ENVIOUSWISPR_PREVIEW_MODEL_DIRECTORY`, `ENVIOUSWISPR_ASR_ENGINE`, `ENVIOUSWISPR_ASR_LANGUAGE`,
`ENVIOUSWISPR_POLISH_PROVIDER`, `ENVIOUSWISPR_EG1_SERVER_EXE`, or `ENVIOUSWISPR_EG1_MODEL_PATH` overrides.

```powershell
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --synthetic-hotkey --packaged
dotnet run --no-build --project .\tools\app-journey-uat\EnviousWispr.AppJourney.Uat.csproj `
  -c Release -- --english-parakeet --packaged --clean-user
```
