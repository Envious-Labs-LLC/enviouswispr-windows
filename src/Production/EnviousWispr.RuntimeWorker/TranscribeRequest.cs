using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.RuntimeWorker;

internal sealed record TranscriptionEngineCreation(
    ITranscriptionEngine Engine,
    bool UsedFallback,
    AppError? DegradedError);

/// <summary>One take, from the shared audio to the words.</summary>
/// <remarks>In its own file so the tests compile it and drive it with a stand-in engine behind the real request. Ref: #759.</remarks>
internal static class TranscribeRequest
{
    public static async Task<RuntimeWorkerResponse> TranscribeAsync(
        int protocolVersion,
        RuntimeWorkerRequest request,
        TranscriptionEngineCreation? engineCreation,
        SpeechPresenceCheck? speechCheck,
        bool checksSpeech,
        UatRuntimePhaseJournal? phaseJournal,
        Action<string, double?>? onProgress = null)
    {
        if (engineCreation is null || request.Transcription is not { SampleCount: > 0 } transcription)
        {
            return Failure(request.RequestId, AppErrorCode.TranscriptionFailed);
        }

        try
        {
            var samples = new float[transcription.SampleCount];
            using var map = MemoryMappedFile.OpenExisting(
                transcription.MemoryMapName,
                MemoryMappedFileRights.Read);
            using var view = map.CreateViewStream(
                0,
                checked((long)transcription.SampleCount * sizeof(float)),
                MemoryMappedFileAccess.Read);
            view.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
            var sessionId = new DictationSessionId(transcription.SessionId);
            using var requestPhase = phaseJournal?.BeginRequest(sessionId.Value, request.RequestId);
            phaseJournal?.Record(UatRuntimePhase.RealRequestAdmitted, sessionId.Value, request.RequestId);
            var audio = new CapturedAudio(
                sessionId,
                samples,
                ParakeetTranscriptionEngine.RequiredSampleRate,
                Channels: 1,
                WantsWordTimes: transcription.WantsWordTimes);
            // THE TAKE CARRIES ITS LANGUAGE (#241, #358). A request without one keeps the engine's
            // load-time setting; an unrecognized code is refused; Whisper runs 99+ languages and
            // Parakeet pins script selection across its 25 supported European languages.
            string? language = null;
            if (transcription.Language is { } requested &&
                !WhisperLanguageCodes.TryNormalize(requested, out language))
            {
                return Failure(request.RequestId, AppErrorCode.TranscriptionFailed);
            }

            // NOBODY SPOKE, NO ENGINE: speech models invent words over silence and noise (#552).
            // The quiet last piece of a dictation that already has words is held to a clear voice (#609).
            var presence = speechCheck?.Judge(samples, transcription.ClearVoiceOnly);
            if (presence is { HasSpeech: false } silent)
            {
                return NobodySpoke(silent.HighestScore);
            }

            RuntimeWorkerResponse NobodySpoke(float highestScore) => new(
                protocolVersion,
                request.RequestId,
                Status: "complete",
                new RuntimeWorkerTranscript(
                    sessionId.Value,
                    string.Empty,
                    engineCreation.Engine.EngineId,
                    [],
                    engineCreation.UsedFallback,
                    engineCreation.DegradedError,
                    NoSpeechScore: highestScore));

            onProgress?.Invoke("DecodeStarted", 0.0);
            var transcript = engineCreation.Engine is IProgressReportingTranscriptionEngine progressEngine
                ? await progressEngine.TranscribeAsync(audio, language, onProgress)
                : language is not null &&
                  engineCreation.Engine is ILanguageSelectableTranscriptionEngine selectable
                    ? await selectable.TranscribeAsync(audio, language)
                    : await engineCreation.Engine.TranscribeAsync(audio);
            // ONLY MARKS, AND NO CLEAR VOICE: Whisper writes "." or "-" over a breath or a click that passed the check
            // above. Words are never dropped this way, because the check misses short ones (#730).
            if (presence is { Failed: false } &&
                !string.IsNullOrWhiteSpace(transcript.Text) &&
                !WhisperNonSpeechFilter.ContainsLetterOrDigit(transcript.Text) &&
                speechCheck!.Judge(samples, clearVoiceOnly: true) is { HasSpeech: false } faint)
            {
                return NobodySpoke(faint.HighestScore);
            }

            var usedFallback = engineCreation.UsedFallback || transcript.UsedFallback;
            var degradedError = transcript.DegradedError ?? engineCreation.DegradedError;
            return new RuntimeWorkerResponse(
                protocolVersion,
                request.RequestId,
                Status: "complete",
                new RuntimeWorkerTranscript(
                    transcript.SessionId.Value,
                    transcript.Text,
                    transcript.EngineId,
                    transcript.TokenTimings ?? [],
                    usedFallback,
                    degradedError,
                    transcript.DetectedLanguage,
                    transcript.RecognitionLanguage,
                    transcript.DetectedLanguageConfidence,
                    transcript.CutShort,
                    SpeechCheckOff: checksSpeech && presence is not { Failed: false }));
        }
        catch (TranscriptionEngineException exception)
        {
            return new RuntimeWorkerResponse(
                protocolVersion,
                request.RequestId,
                Status: "failed",
                Error: exception.Error);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            return Failure(request.RequestId, AppErrorCode.TranscriptionFailed);
        }

        RuntimeWorkerResponse Failure(Guid requestId, AppErrorCode code) => new(
            protocolVersion,
            requestId,
            Status: "failed",
            Error: new AppError(code, AppErrorStage.FinalAsr, CanRetry: true));
    }
}
