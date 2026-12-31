using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using EnviousWispr.ASR;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.RuntimeWorker;

const int protocolVersion = 1;

var parentProcessId = ReadIntegerArgument(args, "--parent-pid");
var healthDelayMilliseconds = ReadIntegerArgument(args, "--health-delay-ms", defaultValue: 0);
// Test-only: health is answered only once this file exists, so a test says when the worker is ready.
var testHealthGate = ReadStringArgument(args, "--test-health-gate");
// Test-only opt-in: exercise successful worker responses without loading a speech model.
var testTranscribeStub = args.Contains("--test-transcribe-stub", StringComparer.Ordinal);
// Test-only: the stubbed take is answered as the speech check answers one that holds nobody.
var testHeardNothing = args.Contains("--test-heard-nothing", StringComparer.Ordinal);
// Test-only: a stubbed transcription that takes this long, so a wedged worker can be staged.
var transcribeDelayMilliseconds = ReadIntegerArgument(args, "--transcribe-delay-ms", defaultValue: 0);
// Test-only: a shutdown request that takes this long to honour, so a slow teardown can be staged.
var shutdownDelayMilliseconds = ReadIntegerArgument(args, "--shutdown-delay-ms", defaultValue: 0);
// Test-only: emit startup or decode progress heartbeats spaced by this delay without loading a model.
var testStartupProgressMilliseconds = ReadIntegerArgument(args, "--test-startup-progress-ms", defaultValue: 0);
var testDecodeProgressMilliseconds = ReadIntegerArgument(args, "--test-decode-progress-ms", defaultValue: 0);
// Test-only: each progress line and reply to "health" and "transcribe" waits for <path>.1, then <path>.2, and so on,
// so a test says when each step happens.
var testStepGate = ReadStringArgument(args, "--test-step-gate");
var testSteps = 0;
// Given, this process works out who speaks when in one recording instead of turning speech into words (#836).
var speakerModel = ReadStringArgument(args, "--speaker-model");
// Test-only: speaker detection without a model, and how long it takes over each stretch.
var testSpeakersStub = args.Contains("--test-speakers-stub", StringComparer.Ordinal);
var speakerDelayMilliseconds = ReadIntegerArgument(args, "--test-speakers-delay-ms", defaultValue: 0);
if (parentProcessId <= 0 ||
    healthDelayMilliseconds < 0 ||
    transcribeDelayMilliseconds < 0 ||
    shutdownDelayMilliseconds < 0 ||
    testStartupProgressMilliseconds < 0 ||
    testDecodeProgressMilliseconds < 0 ||
    speakerDelayMilliseconds < 0)
{
    return 2;
}

Process parent;
try
{
    parent = Process.GetProcessById(parentProcessId);
}
catch (ArgumentException)
{
    return 3;
}

var phaseJournal = UatRuntimePhaseJournal.FromEnvironment(parentProcessId);
var writeGate = new SemaphoreSlim(1, 1);
TranscriptionEngineCreation? engineCreation = null;
SpeechPresenceCheck? speechCheck = null;
ISpeakerDetector? speakerDetector = null;
// Which engine this process runs decides whether its takes are checked for speech (#552).
var engineName = ReadStringArgument(args, "--asr-engine");

try
{
    using (parent)
    {
        parent.EnableRaisingEvents = true;
        parent.Exited += (_, _) => Environment.Exit(24);

        while (await Console.In.ReadLineAsync() is { } line)
        {
            RuntimeWorkerRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<RuntimeWorkerRequest>(line);
            }
            catch (JsonException)
            {
                await WriteResponseAsync(
                    writeGate,
                    new RuntimeWorkerResponse(
                        protocolVersion,
                        RequestId: Guid.Empty,
                        Status: "invalid"));
                continue;
            }

            if (request is null ||
                request.ProtocolVersion != protocolVersion ||
                request.RequestId == Guid.Empty)
            {
                await WriteResponseAsync(
                    writeGate,
                    new RuntimeWorkerResponse(
                        protocolVersion,
                        request?.RequestId ?? Guid.Empty,
                        Status: "invalid"));
                continue;
            }

            if (string.Equals(request.Command, "health", StringComparison.Ordinal))
            {
                if (healthDelayMilliseconds > 0)
                {
                    await Task.Delay(healthDelayMilliseconds);
                }

                while (testHealthGate is not null && !File.Exists(testHealthGate))
                {
                    await Task.Delay(10);
                }

                if ((testSpeakersStub || speakerModel is not null) && speakerDetector is null)
                {
                    try
                    {
                        speakerDetector = testSpeakersStub
                            ? new StubSpeakerDetector(speakerDelayMilliseconds)
                            : SpeakerDetector.Open(
                                speakerModel!,
                                ReadStringArgument(args, "--asr-transcribe-library-directory")
                                    ?? CohereWorkerEngine.DefaultLibraryDirectory);
                    }
                    catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                    {
                        await WriteResponseAsync(
                            writeGate,
                            SpeakerRequest.Failure(protocolVersion, request.RequestId));
                        return 4;
                    }
                }

                if (testTranscribeStub && testStartupProgressMilliseconds > 0)
                {
                    string[] stages = ["ModelInitStarted", "WeightsMapped", "ExecutionProviderReady"];
                    foreach (var stage in stages)
                    {
                        await TestStepAsync();
                        await WriteProgressAsync(writeGate, protocolVersion, request.RequestId, stage, progress: null);
                        await Task.Delay(testStartupProgressMilliseconds);
                    }
                }
                else if (!testTranscribeStub && engineCreation is null)
                {
                    try
                    {
                        engineCreation = await Task.Run(() => CreateTranscriptionEngine(
                            args,
                            stage => EmitProgressSync(writeGate, protocolVersion, request.RequestId, stage, null)));
                    }
                    catch (TranscriptionEngineException exception)
                    {
                        await WriteResponseAsync(
                            writeGate,
                            new RuntimeWorkerResponse(
                                protocolVersion,
                                request.RequestId,
                                Status: "failed",
                                Error: exception.Error));
                        return 4;
                    }

                    // After the engine, which arranges where native libraries are found.
                    speechCheck = engineCreation is null
                        ? null
                        : SpeechPresenceCheck.TryLoadFor(
                            engineName,
                            Path.Combine(AppContext.BaseDirectory, SpeechPresenceCheck.RelativeModelPath));
                }

                await TestStepAsync();
                await WriteResponseAsync(
                    writeGate,
                    new RuntimeWorkerResponse(
                        protocolVersion,
                        request.RequestId,
                        Status: "ready"));
                continue;
            }

            if (string.Equals(request.Command, "transcribe", StringComparison.Ordinal))
            {
                if (testTranscribeStub && testDecodeProgressMilliseconds > 0)
                {
                    await TestStepAsync();
                    await WriteProgressAsync(writeGate, protocolVersion, request.RequestId, "DecodeStarted", 0.0);
                    await Task.Delay(testDecodeProgressMilliseconds);
                    await TestStepAsync();
                    await WriteProgressAsync(writeGate, protocolVersion, request.RequestId, "DecodeStep", 0.5);
                    await Task.Delay(testDecodeProgressMilliseconds);
                }
                else if (testTranscribeStub && transcribeDelayMilliseconds > 0)
                {
                    await Task.Delay(transcribeDelayMilliseconds);
                }

                var response = testTranscribeStub && request.Transcription is { } transcription
                    ? new RuntimeWorkerResponse(
                        protocolVersion,
                        request.RequestId,
                        Status: "complete",
                        new RuntimeWorkerTranscript(
                            transcription.SessionId,
                            string.Empty,
                            "test-transcribe-stub",
                            // A REQUEST FOR WORD TIMES COMES BACK AS ONE MEASURED WORD, for the same reason.
                            transcription.WantsWordTimes
                                ? [new TranscriptTokenTiming("word", TimeSpan.Zero, TimeSpan.FromSeconds(1), EndMeasured: true)]
                                : [],
                            UsedFallback: false,
                            // ECHOED, so a test can read which language the request carried.
                            RecognitionLanguage: transcription.Language,
                            // The score says whether the request asked for a clear voice only, so a test can read it.
                            NoSpeechScore: testHeardNothing ? transcription.ClearVoiceOnly ? 0.41 : 0.04 : null))
                    : await TranscribeRequest.TranscribeAsync(
                        protocolVersion,
                        request,
                        engineCreation,
                        speechCheck,
                        SpeechPresenceCheck.AppliesTo(engineName),
                        phaseJournal,
                        (stage, progress) => EmitProgressSync(writeGate, protocolVersion, request.RequestId, stage, progress));
                await TestStepAsync();
                try
                {
                    await WriteResponseAsync(writeGate, response);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    if (!testTranscribeStub)
                    {
                        phaseJournal?.Record(UatRuntimePhase.ResponsePublicationFailed, request.Transcription?.SessionId, request.RequestId);
                    }

                    throw;
                }

                if (!testTranscribeStub && engineCreation is not null && request.Transcription is { SampleCount: > 0 } published)
                {
                    phaseJournal?.Record(
                        response.Status == "complete" ? UatRuntimePhase.ResponsePublished : UatRuntimePhase.ResponseFailedPublished,
                        published.SessionId,
                        request.RequestId);
                }

                continue;
            }

            if (string.Equals(request.Command, "speakers-feed", StringComparison.Ordinal))
            {
                await WriteResponseAsync(writeGate, SpeakerRequest.Feed(protocolVersion, request, speakerDetector));
                continue;
            }

            if (string.Equals(request.Command, "speakers-finish", StringComparison.Ordinal))
            {
                await WriteResponseAsync(writeGate, SpeakerRequest.Finish(protocolVersion, request, speakerDetector));
                continue;
            }

            if (string.Equals(request.Command, "shutdown", StringComparison.Ordinal))
            {
                if (shutdownDelayMilliseconds > 0)
                {
                    await Task.Delay(shutdownDelayMilliseconds);
                }

                await WriteResponseAsync(
                    writeGate,
                    new RuntimeWorkerResponse(
                        protocolVersion,
                        request.RequestId,
                        Status: "stopping"));
                return 0;
            }

            await WriteResponseAsync(
                writeGate,
                new RuntimeWorkerResponse(
                    protocolVersion,
                    request.RequestId,
                    Status: "unsupported"));
        }
    }
}
finally
{
    speakerDetector?.Dispose();
    speechCheck?.Dispose();
    (engineCreation?.Engine as IDisposable)?.Dispose();
}

return 0;

async Task TestStepAsync()
{
    if (testStepGate is null)
    {
        return;
    }

    var released = $"{testStepGate}.{++testSteps}";
    while (!File.Exists(released))
    {
        await Task.Delay(10);
    }
}

static TranscriptionEngineCreation? CreateTranscriptionEngine(
    string[] arguments,
    Action<string>? onStage = null)
{
    var modelDirectory = ReadStringArgument(arguments, "--asr-model-directory");
    if (modelDirectory is null)
    {
        return null;
    }

    var engineText = ReadStringArgument(arguments, "--asr-engine") ?? "parakeet";
    // Read as text until the two sizes are stored choices; no screen or setting reaches this yet (#519).
    if (CohereWorkerEngine.ModelIdFor(engineText) is { } cohereModelId)
    {
        return CreateCohereEngine(arguments, modelDirectory, cohereModelId, onStage);
    }

    var providerText = ReadStringArgument(arguments, "--asr-provider") ?? "cpu";
    var modelPackText = ReadStringArgument(arguments, "--asr-model-pack") ?? "quantized";
    if (!FinalAsrEngineChoices.TryParse(engineText, out var engineKind) ||
        !Enum.TryParse<RuntimeProviderKind>(providerText, ignoreCase: true, out var provider))
    {
        throw new TranscriptionEngineException(new AppError(
            AppErrorCode.RuntimeProviderUnavailable,
            AppErrorStage.FinalAsr,
            CanRetry: true));
    }

    var intraOpThreads = ReadIntegerArgument(arguments, "--asr-intra-op-threads", defaultValue: 1);
    var interOpThreads = ReadIntegerArgument(arguments, "--asr-inter-op-threads", defaultValue: 1);
    var maximumTokensPerStep = ReadIntegerArgument(arguments, "--asr-maximum-tokens-per-step", defaultValue: 10);
    if (engineKind == FinalAsrEngine.Whisper)
    {
        return CreateWhisperEngine(arguments, modelDirectory, provider, intraOpThreads, onStage);
    }

    if (engineKind != FinalAsrEngine.Parakeet ||
        !Enum.TryParse<ParakeetModelPack>(modelPackText, ignoreCase: true, out var modelPack))
    {
        throw new TranscriptionEngineException(new AppError(
            AppErrorCode.RuntimeProviderUnavailable,
            AppErrorStage.FinalAsr,
            CanRetry: true));
    }

    var allowFullPrecisionFallback = !arguments.Contains("--asr-disable-fp32-fallback", StringComparer.Ordinal);
    // PARAKEET RUNS ON THE PROCESSOR, so there is no card to fall back from.
    var engine = new ParakeetTranscriptionEngine(new ParakeetEngineOptions(
        modelDirectory,
        provider,
        modelPack,
        intraOpThreads,
        interOpThreads,
        maximumTokensPerStep,
        AllowFullPrecisionFallback: allowFullPrecisionFallback,
        OnInitStage: onStage));
    return new TranscriptionEngineCreation(engine, UsedFallback: false, DegradedError: null);
}

static TranscriptionEngineCreation CreateWhisperEngine(
    string[] arguments,
    string modelDirectory,
    RuntimeProviderKind provider,
    int threadCount,
    Action<string>? onStage = null)
{
    var packText = ReadStringArgument(arguments, "--asr-whisper-model-pack") ?? "quantized";
    if (!Enum.TryParse<WhisperModelPack>(packText, ignoreCase: true, out var pack))
    {
        throw new TranscriptionEngineException(new AppError(
            AppErrorCode.ModelPackUnavailable,
            AppErrorStage.FinalAsr,
            CanRetry: true));
    }

    // ONE ENGINE, NO SECOND ONE INSIDE THIS PROCESS. A take that fails on the card is made again on the
    // processor by the app's own processor worker, which also records that the card failed. Ref: #521.
    var engine = new WhisperTranscribeEngine(new WhisperEngineOptions(
        Path.Combine(modelDirectory, WhisperModelFileNames.For(pack)),
        provider,
        pack,
        threadCount,
        ReadStringArgument(arguments, "--asr-whisper-language"),
        OnInitStage: onStage,
        LibraryDirectory: ReadStringArgument(arguments, "--asr-transcribe-library-directory")));
    return new TranscriptionEngineCreation(engine, UsedFallback: false, DegradedError: null);
}

static TranscriptionEngineCreation CreateCohereEngine(
    string[] arguments,
    string modelDirectory,
    string modelId,
    Action<string>? onStage)
{
    if (!Enum.TryParse<RuntimeProviderKind>(
            ReadStringArgument(arguments, "--asr-provider") ?? "cpu",
            ignoreCase: true,
            out var provider))
    {
        throw new TranscriptionEngineException(new AppError(
            AppErrorCode.RuntimeProviderUnavailable,
            AppErrorStage.FinalAsr,
            CanRetry: true));
    }

    var primary = CohereWorkerEngine.Options(
        modelDirectory,
        modelId,
        provider,
        ReadIntegerArgument(arguments, "--asr-intra-op-threads", defaultValue: 1),
        ReadStringArgument(arguments, "--asr-transcribe-library-directory"),
        onStage);
    var fallback = provider == RuntimeProviderKind.Cpu
        ? null
        : primary with
        {
            Provider = RuntimeProviderKind.Cpu,
            ThreadCount = ReadIntegerArgument(
                arguments,
                "--asr-cpu-fallback-threads",
                defaultValue: Math.Clamp(Environment.ProcessorCount / 4, 2, 8)),
        };
    var creation = new CohereEngineFactory().Create(primary, fallback);
    return new TranscriptionEngineCreation(creation.Engine, creation.UsedFallback, creation.DegradedError);
}

static int ReadIntegerArgument(string[] arguments, string name, int defaultValue = -1)
{
    var value = ReadStringArgument(arguments, name);
    return value is not null && int.TryParse(
        value,
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out var parsed)
        ? parsed
        : defaultValue;
}

static string? ReadStringArgument(string[] arguments, string name)
{
    var index = Array.IndexOf(arguments, name);
    return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
}

static void EmitProgressSync(
    SemaphoreSlim writeGate,
    int version,
    Guid requestId,
    string stage,
    double? progress)
{
    WriteProgressAsync(writeGate, version, requestId, stage, progress).GetAwaiter().GetResult();
}

static async Task WriteProgressAsync(
    SemaphoreSlim writeGate,
    int version,
    Guid requestId,
    string stage,
    double? progress)
{
    try
    {
        await WriteResponseAsync(
            writeGate,
            new RuntimeWorkerResponse(
                version,
                requestId,
                Status: "progress",
                Stage: stage,
                Progress: progress));
    }
    catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
    {
    }
}

static async Task WriteResponseAsync(SemaphoreSlim writeGate, RuntimeWorkerResponse response)
{
    await writeGate.WaitAsync().ConfigureAwait(false);
    try
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response)).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }
    finally
    {
        writeGate.Release();
    }
}
