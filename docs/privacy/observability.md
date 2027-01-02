# Privacy-safe observability contract

The [privacy policy](https://enviouswispr.com/privacy-policy/#windowsapp) is the notice for users; this is a technical reference.

This document defines the only operational diagnostics EnviousWispr for Windows may retain locally,
export, or send to an Envious Labs telemetry endpoint. The code boundary is
`PrivacySafeDiagnosticRecord`; fields not represented by that sealed typed record cannot enter the local
JSONL writer, exporter, or HTTP transport, apart from the `dictationId` of the log on the PC (below).

## Consent and destinations

- Local content-free diagnostics default on with 14-day retention. The user can choose 1–90 days or turn
  new local writes off. Expired records are pruned at startup/settings application even when local writes
  are disabled.
- Anonymous usage metrics (PostHog) and crash reports (Sentry) default ON on fresh installs (`ShareAnonymousTelemetry = true`, `SendCrashReports = true`), matching macOS `PrivacySettingsView` (founder decision 2026-11-24). Users can opt out anytime in Settings (`Share usage metrics` is live-mutable; `Send crash reports` is launch-locked and takes effect when EnviousWispr restarts). Telemetry toggles are never part of onboarding.
- Production telemetry endpoints must use HTTPS, contain no URL credentials, query, or fragment. Plain
  HTTP is accepted only for an explicitly enabled loopback UAT process. Missing PostHog or Sentry keys cleanly no-op with zero startup errors, and automated UAT or `ENVIOUSWISPR_DISABLE_TELEMETRY=1` suppresses remote sends automatically.
- Windows events are unmistakably differentiated from macOS and Android: PostHog stamps `app = "enviouswispr-windows"`, `platform = "windows"`, `$os = "Windows"`, `os_version`, `app_version`, `release_channel`, `packaging`, `environment`, `process_launch_id`, and `telemetry_policy_version = 6`; Sentry stamps `release = "EnviousLabsLLC.EnviousWispr@<version>"`, `platform = "csharp"`, `contexts.os = { name: "Windows", version, build }`, `app.platform = "windows"`, and `app.build_type` (`release` or `debug`, derived from the compilation configuration and kept independent of `environment`).
- Consent is machine-local. Portable profiles never import or export local-diagnostic or telemetry choices.
- Turning usage metrics off stops new records and drops the in-memory PostHog upload queue immediately. Telemetry failure, timeout,
  queue pressure, or shutdown cannot block dictation, delivery, settings, or app exit.

## Allowed data dictionary

| Field | Type and bound | Purpose |
|---|---|---|
| `timestamp` | UTC/local-offset timestamp | Order lifecycle and failure events. |
| `event` | `AppEventCode` enum | Content-free lifecycle, crash, performance-stage, recovery, and delivery outcome. |
| `failure` | `AppFailureCategory` enum | Low-cardinality failure grouping. |
| `elapsedMilliseconds` | optional integer, 0–86,400,000 | Bounded stage/runtime duration. Values outside the bound are removed. |
| `provider` | optional `DiagnosticProvider` enum | EG-1, S1-mini, EG-M, Ollama, OpenAI, Anthropic, Gemini, or dictionary model only. No endpoint/model string. |
| `errorCode` | optional `AppErrorCode` enum | Typed product failure, never exception text. |
| `engine` | optional `DiagnosticEngineChoice` enum | Parakeet, Whisper, Cohere Large, or Cohere Small only. |
| `hardwareClass` | optional `DiagnosticHardwareClass` enum | Unknown, CPU-only, GPU-present, or NVIDIA-GPU (earlier test builds wrote NVIDIA-CUDA). No device name, vendor/product ID, memory size, driver version, or fingerprint. |
| `stage` | optional `DeterministicTextStage` enum | Which deterministic cleanup step a record is about: snippet expansion, custom words, filler words, spoken emoji, inverse text normalization, English spelling, or emoji restoration. For snippet expansion, `changed` says only that a snippet fired: never which one, its trigger, or its text. |
| `stageStatus` | optional `DeterministicStageStatus` enum | Completed, Skipped, TimedOut, or Failed. A skipped step is the answer to most questions asked of this pipeline, so it is reported rather than omitted. |
| `changed` | optional boolean | Whether that step altered the text. One bit, never what changed. |
| `runtimeSelection` | optional `DiagnosticRuntimeSelectionReason` enum | Which processing path a run ended up on and what put it there: the graphics card, the processor because no card was available, the processor because the user asked for it, because the card was chosen and would not start, because the card is short on memory, because it has not been checked yet, because its check chose the processor, or because the model only runs on the processor. Also the three ways selection can fail. No device name, no driver version, and never the exception text behind a failed start. |
| `deliveryStage` | optional `DeliveryStage` enum | Where a text delivery was stopped by an unexpected exception: the requested copy, the caret-context capture, or the commit to the target. Set only with `fault`. |
| `fault` | optional `DeliveryFaultKind` enum | The family of the exception that stopped a delivery (invalid operation, disposed object, null reference, cast, argument, COM, Win32, access, I/O, timeout, cancellation, other). A fixed list, never the exception's type name or message. |
| `recognitionLanguage` | optional `DiagnosticRecognitionLanguage` enum | The language a take was recognised in as the engine was told it: Automatic, English, French, German, Spanish, or Other. It is the person's language setting, the same for every take until they change it, never what was said or detected. Absent for an engine that takes no language. |
| `snippetImport` | optional object: `source` and `outcome` enums, optional `failure` enum, six integers 0–100,000 | One snippet import attempt, as macOS reports it: where it came from (paste, a file kind, or Wispr Flow; never a file name), how it ended (completed, nothing found, nothing compatible, nothing approved, list changed, failed) with a fixed failure category, and counts of candidates, added, already had, listed twice, unticked, and left out by the source. Never a trigger, a snippet's text, a file path, or another app's content. Out-of-range values drop the whole object. |
| `wordImport` | optional object: `source` and `outcome` enums, optional `failure` enum, six integers 0–100,000 | One import of words from another dictation app: which app (Wispr Flow or Handy, a fixed list; never a path), how it ended (completed, nothing found, nothing compatible, nothing new, cancelled, list changed, failed) with a fixed failure category, and counts of pairs reviewed, added, already had, corrected differently, that could not be stored, and left out by the source. Never a word, a spelling, a file path, or another app's content. Out-of-range values drop the whole object. |
| `caseRepairDecision` | optional `CaseRepairDecision` enum | Low-cardinality disposition of leading continuation-casing repair during smart insertion (lowered, skipped guard or oracle reason, or kept at sentence or line start). Never carries user words, surrounding context, or paths. |
| `takeOutcome` | optional `DictationTakeOutcome` enum | How one take ended: pasted, copied to the clipboard, not delivered, held for recovery, saved after cancel, too short, cancelled, no sound, no speech, failed, stuck, or interrupted. A fixed list, never what was said. On `DictationCompleted` it says only pasted or copied, and becomes `delivery_outcome` on `dictation.completed`. The `DictationEnded` record that carries the other values, and the `DictationFinalizationWait` record, are written to the local log only and never sent; they leave the PC only in a diagnostic export the person asks for. |
| `pasteKeys` | optional object: `failure` enum (key-down nothing sent, key-down partly sent, key-up failed, unavailable), `inserted` 0–4, `win32Error` 0–65535, `desktop` enum (ordinary, other, could not open), `tries` 1–4 | Present only when Windows did not take the paste keystroke whole: which part, how many events went in, the Windows error number, what kind of desktop had input (never its name), and how many tries the take made. Whether a try worked is the line's own event. Out-of-range values drop the whole object. |
| `speechCheck` | optional object: `audioMilliseconds` 0–86,400,000, `highestScorePercent` 0–100 | A recording judged to hold nobody speaking, so no speech engine ran and nothing was typed: how long it was and the highest score the check saw, to recognise a wrong verdict. Never audio or words. The same object is on a `SpeechCheckLeftOutQuietEnding` record, when the quiet last piece of a longer dictation held no clear voice and was left out while the earlier words were typed. The `SpeechCheckHeardNothing` and `SpeechCheckLeftOutQuietEnding` records that carry it, and the `SpeechCheckUnavailable` record, are written to the local log only and never sent; they leave the PC only in a diagnostic export the person asks for. |
| `systemError` | optional integer 0–65535 | The Windows error number when Windows would not leave a call card out of screen captures (`OverlayCaptureExclusionRefused`), once per run. Never a message, a window, or anything on the card. Written to the local log only and never sent; it leaves the PC only in a diagnostic export the person asks for. |

There is no account ID, install ID, session ID, advertising ID, IP field, device name, username, path,
model ID, locale, transcript length, audio length (apart from `speechCheck`, which is never sent), target-app name, or free-form string field.

The log on the PC can also carry `dictationId`, a random ID that ties together the lines of one dictation or file
transcript. It is on the log line (`LocalDiagnosticLine`), not on the record that is sent, so it is never sent; it
leaves the PC only in a diagnostic export the person asks for.

`stage`, `stageStatus`, and `changed` describe the pipeline, never its contents. They are two fixed
enum members and one bit, so none of them can carry a word somebody said, and `changed` says only THAT
text was altered.

## Forbidden data

The following must never enter an `AppLogEntry`, `PrivacySafeDiagnosticRecord`, diagnostic export, or
telemetry request:

- dictated audio, preview text, raw transcript, deterministic transcript, or polished transcript;
- API keys, credentials, authorization headers, prompts, model responses, or provider response bodies;
- clipboard contents, surrounding text, selection, focused-control value, window title, process path, or
  target-app identity;
- microphone/device names and IDs, model/file paths, model IDs (except the fixed catalog names on the usage events below), user profile paths, or stable machine IDs;
- exception messages, HTTP response bodies, or arbitrary provider strings;
- stack traces, except the code positions a crash report carries (below).

In the diagnostic record a crash is represented only by `UnhandledFailure`, a typed failure category, and an
optional typed error code. Windows may separately create operating-system crash records outside this
product-controlled stream.

## What the two senders add

The record above is what the app keeps and exports. The two network senders add the following, and nothing a
person said or typed.

- Usage counts (PostHog): a random ID made on first use and saved on the PC (not derived from the machine), app
  and Windows versions, hardware buckets, settings choices, and the fixed values of each event. Each one also
  carries `$geoip_disable`, which asks PostHog not to look up a place from the sender's address.
  The events about setup, model downloads and updates carry only numbers, true or false, a version number, or a
  member of a fixed list in code:
  - `onboarding.started`, each time setup is shown from its start: `entry` (fresh, resume, again).
  - `onboarding.screen_viewed`, the first time each setup screen is shown in one visit to setup: `step` (welcome, language,
    speech_pick, speech_compare, polish_intro, polish_pick, polish_see_all, downloads, permissions, key,
    getting_ready, practice, closing, done), `entry` (forward, back, resume), `elapsed_seconds`.
  - `onboarding.completed`, when setup is saved as finished: `elapsed_seconds`, `practice` (succeeded, skipped),
    `speech_model`, `polish_choice` (none, eg_one, ollama, openai, claude, gemini).
  - `model_delivery.attempt_completed`, when a model download attempt ends: `model` (parakeet-ultra,
    cohere-transcribe-large, cohere-transcribe-small, whisper-large-v3-turbo, whisper-small, eg-1, eg-1-mini,
    eg-1-micro, s1-mini, eg-m, or other), `result` (ok, failed, cancelled), `failure` (the download's failure category, absent
    when it succeeded), `seconds`, `during_setup`.
  - `update.offered`, when a copy from our website finds a newer version, once for each version in one run:
    `from_version`, `to_version`, `automatic` (whether automatic updates are on).
  - `update.check_failing`, once in one run, when the check for updates has had no answer for 6 hours although
    Windows says there is a network: `from_version`.
  - `update.install_started`, when an update starts to install in a copy from our website: `from_version`,
    `to_version`, `source` (button, automatic).
  - `update.install_completed`, on the first start of the new version: `from_version`, `to_version`, `source`
    (button, automatic).
  - `update.install_failed`, when an update attempt ends without the new version: `from_version`, `reason`
    (download_failed, unverified, not_unpacked, not_installed, busy, cancelled, app_closed, failed), `source`
    (button, automatic).
  - `update.automatic_given_up`, when automatic updates stop trying a version and offer it openly:
    `from_version`, `to_version`, `reason` (download_failed, unverified, not_unpacked, waited_too_long).
- Sending a meeting note to a notes app adds one usage count, `meeting.note_sent`, for each finished send or update:
  `note_app` (obsidian, notion, onenote), `action` (sent, updated) and `result` (done, or one of not_set_up, nothing_to_send,
  vault_missing, folder_missing, place_read_only, note_locked, write_failed, note_missing, timed_out, unsure,
  record_not_saved, newer_version, signed_out, not_allowed, other_workspace, has_other_pages, too_long,
  sign_in_unreadable, app_missing, conflict, failed). Never a vault, folder, page or workspace name, a page or client ID, a sign-in token, a path, a title, or
  any word of the note.
- Crash reports (Sentry): the exception's type and numeric code, never its message; stack frames as function names,
  file names without folders, line numbers, and code offsets; system and engine facts; recent events; and the usage
  ID while usage counts are on, otherwise a fresh random one.
- Both pass a second sanitizer before sending. Each is turned off by its own switch in the privacy settings.
- The sanitizer strips user profile paths (`C:\Users\<name>\...` and `/Users/<name>/...`), strings over 100 characters,
  API keys, hex tokens, email addresses, and `server_name`. IP inference is disabled for crash reports
  (`sdk.settings.infer_ip = "never"`).

## What the app never collects or does

- The app takes no pictures of your screen.
- What "Use what's on screen" reads is held in memory and dropped when the dictation ends. It is not written to disk,
  history, or diagnostics, with one exception: when the app fixes a misspelled name and "Learn new words" is on, it can
  save that name in your Dictionary on this PC, together with the way it was heard. Local diagnostics record only facts
  such as whether a read worked, how long it took and whether it changed anything.
- Password boxes, password managers, remote desktop and virtual machine windows, windows that run with higher rights
  than the app (such as an administrator window), EnviousWispr's own windows, and the apps you skip are not read.
- The name of the program you were dictating into, which a polish provider receives, comes from the program's own name,
  never a window title.
- If a dictation is interrupted or fails before its words are saved, its recording stays encrypted on your PC until the
  words are recovered, you discard it, or you delete all data.

## Local retention and export

- The active JSONL file is capped at 5 MiB and trims to the newest valid records near 4 MiB.
- Retention pruning strictly reparses each line into `LocalDiagnosticLine` and drops expired,
  malformed, extra-field, or unknown-enum records.
- Export never copies the raw diagnostic file. It reparses with unknown-member rejection, applies the
  current retention window, reserializes only allowed typed records, and atomically promotes the result.
- Exporting to the active source path is refused. A failed export leaves the existing destination intact or
  replaces it only with a fully written valid file.

## Review and release gate

Automated redaction tests deliberately inject transcript-shaped content, Windows and macOS user paths, API keys, hex tokens, and emails into the diagnostic and telemetry pipelines and require them to be scrubbed both at write time and in `beforeSend`. The loopback UAT requires zero requests before consent and exactly one typed
request after consent. Any future field addition, crash SDK, endpoint, install identifier, sampling scheme,
or correlation token requires a new privacy review and matching allowlist/redaction tests before release.

This document must be updated and reviewed before any account system, telemetry schema, stable identifier, crash SDK,
endpoint, provider, retention, or data-processing purpose changes.
