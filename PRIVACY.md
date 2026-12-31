# Engineering privacy notice

This notice describes what EnviousWispr for Windows does with your information, in the words of the people who
build it. The [privacy policy](https://enviouswispr.com/privacy-policy/#windowsapp) is the notice for users.

## Local dictation

Microphone audio stays on the user's PC. Parakeet, Whisper, and Cohere transcription, deterministic
processing, EG-1, and local Ollama polish run locally. Live preview is display-only and cannot enter final processing,
history, analytics, or delivery. Audio is not an Envious Labs telemetry field.

Settings, dictionaries, snippets, optional history, model packs, recovery state, and privacy-safe local
diagnostics are stored outside the replaceable install directory. Provider keys are stored through Windows
Credential Manager. Import/export excludes credentials and machine-local observability consent.

While history is on, the app keeps your dictation text and a recording of your dictations on your PC, so you can
play them back (at most 100 recordings and 512 MB). Meetings keep their audio, transcript, and notes on your PC.

Speaker labels in a file transcript are worked out on your PC. Names you type stay in your History on this PC. A
cloud polish provider gets the words of each turn, never the names you type.

If a dictation is interrupted or fails before its words are saved, its recording stays encrypted on your PC
until the words are recovered, you discard it, or you delete all data.

## Use what’s on screen

This setting is on by default. It is used when AI polish and automatic paste are on. A dictation that skips AI polish also
skips it. You can turn it off in Dictation Settings, under Clipboard, or leave single apps out under "Apps to skip".

When you start a dictation, the app reads the window you are dictating into: the text box you are in, the
window's title and visible text, and, when you are in a large text box on a web page, the address of that page.
It uses this to put an email greeting and sign-off on their own lines and, when you dictate in English, to spell
file names and the names of people, companies and products the way the screen shows them. In code editors,
terminals and coding agent apps it writes names from your code that way too. Small models that come with the app
help decide whether a name on screen is the one you said. The app takes no pictures of your screen.

Reading and these changes happen on your PC, and the changes are made after any polish, so the window's text is
never part of a request to a polish provider and never reaches Envious Labs. What was read is held in memory and
dropped when the dictation ends. It is not written to disk, history, or diagnostics, with one exception: when the
app fixes a misspelled name and "Learn new words" is on, it can save that name in your Dictionary on this PC,
together with the way it was heard. A saved name is then used like any other word in your Dictionary, so it can be
part of later text, including text a polish provider receives. Local diagnostics record only facts such as whether
a read worked, how long it took and whether it changed anything. Password boxes, password managers, remote
desktop and virtual machine windows, windows that run with higher rights than the app (such as an administrator
window), EnviousWispr's own windows, and the apps you skip are not read.

## Optional cloud polish

Cloud polish is off until you choose it. The choices are your own OpenAI, Anthropic, or Google Gemini API
key, **Sign in with ChatGPT**, or a hosted Ollama model (reached through the Ollama program on your PC, which
forwards it). Your text goes to the provider under your own account and terms. Envious Labs is not a text proxy.

The provider receives:

- the transcript text, including a History entry you ask the app to polish again, a dictation recovered after
  a crash, which is processed at the next start, and the transcript of a file you transcribe with polish
  turned on (the file's audio stays on your PC). The text of your snippets is hidden from the provider in live
  dictation, in a recovered dictation, and when you polish a History entry again. A History entry saved by a
  version of the app that could not do this yet is sent as it reads, snippets included. A file transcript has no
  snippets filled into it;
- for a live dictation, and for a cancelled dictation that is recovered, the name of the program you were dictating into
  (from the program's own name, never a window title);
- our cleanup instructions, the name of the model, and your language or translation setting.

It does not receive audio, your custom-word list, or what is on your screen. A provider failure returns the last
valid deterministic result.

A meeting summary from a cloud provider is sent only when you ask for one. The provider receives the transcript
with its times and speaker labels, your notes, the names of the people on the call that the summary shows, and
the name, and the role or company, you entered under "About you".

## Diagnostics and operational sharing

Local diagnostics contain only sealed enums, bounded durations, timestamps, coarse engine/hardware classes,
typed failure/error categories, which deterministic text-cleanup step a record is about, whether that step
completed or was skipped, one boolean saying whether it altered the text, the counts and fixed outcome of a snippet import or of a word import from another app (never a trigger, a snippet's text, or a word), and, for a recording judged to hold no speech, its length and a score, which are never sent. They cannot carry transcript,
audio, keys, clipboard, surrounding text, paths, model IDs, account names, device names/IDs, exception
messages, or stack traces. The step name and its status are fixed enum members and the alteration flag is a
single bit, so none of the three can carry a word that was said, and the flag says only THAT text changed.

The field-by-field list is the approved data dictionary in `docs/privacy/observability.md`, and that
document is authoritative. A build gate compares it against the record that crosses the network, so a
field cannot ship undisclosed. The paragraph above is the plain-language summary of the same promise. Local diagnostics
default on with a 14-day retention setting that the user can disable or change from 1 to 90 days. The app removes older
records when it starts and when the setting changes. A record can carry a random ID for a dictation.

Anonymous usage counts (sent to PostHog) and crash reports (sent to Sentry) are on for new installs. Turn either
off in the privacy settings: `Share usage metrics` stops at once, and `Send crash reports` stops after a restart.

Usage counts carry a random ID made on first use and saved on your PC, the app and Windows versions, a broad
hardware class, which speech engine and polish provider are in use, some setting choices, how long steps took,
and which errors happened. They also say which setup steps were reached, and which model downloads and updates
ran and how they ended.

Crash reports carry the kind of error and its numeric code, the places in the code it passed through (function
names, file names without folders, and line numbers), app and system facts, and recent usage events. They do not
carry the error's own message text. While usage counts are on they carry the same random ID; otherwise a new one.

Neither carries words you said or typed. The services that receive them see your internet address, as any web
service does. Both pipelines run a dual-stage privacy sanitizer that strips user profile paths (`C:\Users\<name>\...` and `/Users/<name>/...`), strings over 100 characters, API keys, hex tokens, email addresses, and `server_name`, with IP inference disabled (`sdk.settings.infer_ip = "never"`).

## Send Feedback

Send Feedback sends what you write to Sentry, with the email address if you type one and, while "Include
privacy-safe diagnostics" is on, app and system facts, some setting choices and recent event codes. It sends no logs, screenshots, or
recordings. Before sending, the app removes email addresses, the user name in file paths, and keys it recognizes
from your message. It cannot recognize every key, so do not paste passwords or keys there.

## Other connections

The app downloads speech and polish models when you ask, from Envious Labs' model servers or Hugging Face, and
checks enviouswispr.com at most once a day for updated setup rules, sending nothing about you. While Ollama is
running on your PC, the app also asks ollama.com which hosted models exist, sending no text. When you
download an Ollama model, the app asks the Ollama app on your PC to fetch it. A copy installed
from our website asks enviouswispr.com for the newest version when it starts, once a day, and when you press Check for
updates. The answer comes from our release on GitHub. The request carries no ID and nothing about you, and an update is
downloaded only when you press Install update. An install from the Microsoft Store uses the Store to check for updates.

When you set up cloud polish, the app sends your key or sign-in token to the provider you chose, to check it and list its
models. Sign in with ChatGPT opens OpenAI's page in your browser, and the app then contacts OpenAI to get, renew and end
that sign-in. The installer can download the Visual C++ runtime from Microsoft, and Windows can contact certificate
services to check our signature. None of these requests carries anything you said or typed.

## User control and deletion

Users can disable local diagnostics, export the allowlisted diagnostic record, clear optional history and
recovery text, delete provider keys, and uninstall the app. Repair, update, and uninstall preserve the user
data directory by design. "Delete all EnviousWispr data", in App Settings under Backup, removes everything the app
saved on the PC, including provider keys and the models it downloaded. Models kept by Ollama and files you exported stay.
The app asks you to confirm, closes, and tells you the next time it opens if something could not be removed. Cloud providers control data already sent to them under the user's account and
their own retention policy.

EnviousWispr does not require an Envious Labs account in the implemented offline product. This notice must
be updated and reviewed before any account system, telemetry schema, stable identifier, crash SDK, endpoint,
provider, retention, or data-processing purpose changes.
