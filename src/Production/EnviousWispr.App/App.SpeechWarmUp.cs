using System.Buffers.Binary;
using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Runtime;
using Microsoft.Win32;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace EnviousWispr.App;

/// <summary>
/// Getting a Cohere model ready before a person dictates with it. It runs outside the session hold, so
/// whatever is serving dictation keeps serving: the previous model on a switch, or the same model on
/// the processor after an app or graphics driver update. Ref: #519.
/// </summary>
public partial class App
{
    private const string WarmUpSentence =
        "The quick brown fox jumps over the lazy dog. Then it rests by the river for a while, " +
        "watching the boats go past and listening to the wind in the trees.";

    // A warm-up that failed is not tried again this run; the ordinary start has its own fallback.
    private readonly HashSet<FinalAsrEngine> _warmUpFailed = [];
    private SpeechWarmUpLedger? _speechWarmUpLedger;
    private readonly SemaphoreSlim _speechWarmUpGate = new(1, 1);

    private SpeechWarmUpLedger WarmUpLedger =>
        _speechWarmUpLedger ??= new SpeechWarmUpLedger(Path.Combine(_dataDirectory, "speech-warmup.json"));

    private static bool IsCohereEngine(FinalAsrEngine engine) =>
        engine is FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall;

    /// <summary>The app version and every graphics driver version: a change in either makes a model cold again.</summary>
    private string WarmUpStamp()
    {
        var drivers = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            using var displays = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var name in displays?.GetSubKeyNames() ?? [])
            {
                if (!name.All(char.IsAsciiDigit))
                {
                    continue;
                }

                using var adapter = displays!.OpenSubKey(name);
                if (adapter?.GetValue("DriverVersion") is string version)
                {
                    drivers.Add(version);
                }
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Unreadable drivers leave the app version alone to say when to warm up again.
        }

        return $"{CurrentAppVersion()}|{string.Join(',', drivers)}";
    }

    private bool NeedsWarmUp(FinalAsrEngine engine, HardwareSnapshot? hardware) =>
        IsCohereEngine(engine) &&
        hardware is not null &&
        !_warmUpFailed.Contains(engine) &&
        CohereRuntimeSelector.Select(hardware).Provider == RuntimeProviderKind.Vulkan &&
        WarmUpLedger.ProviderFor(SpeechModels.For(engine).ModelId, WarmUpStamp()) is null;

    /// <summary>Where this PC runs a Cohere model: what the warm-up timed, or the processor until it has.</summary>
    private RuntimeProviderKind CohereProvider(FinalAsrEngine engine, CohereRuntimeSelection selection)
    {
        if (selection.Provider == RuntimeProviderKind.Cpu || _warmUpFailed.Contains(engine))
        {
            return selection.Provider;
        }

        return WarmUpLedger.ProviderFor(SpeechModels.For(engine).ModelId, WarmUpStamp()) ?? RuntimeProviderKind.Cpu;
    }

    /// <summary>
    /// A model picked before it is on this PC changes nothing until its download ends: the one that is
    /// running keeps taking dictation.
    /// </summary>
    /// <summary>
    /// What has to happen before the engines are swapped, outside the session hold. True when the
    /// caller should look again: the swap was not wanted, warming up took time, or the choice moved.
    /// </summary>
    private async Task<bool> PrepareSpeechSwapAsync()
    {
        var wanted = RequestedFinalEngine();
        var keepRunning = await KeepsRunningSpeechModelAsync(wanted).ConfigureAwait(true);
        if (Leaving || wanted != RequestedFinalEngine())
        {
            return true;
        }

        if (keepRunning)
        {
            _transcriptionReconfigurePending = false;
            _pendingSpeechReconfigureCompletion?.TrySetResult();
            return true;
        }

        return await WarmUpSpeechModelIfNeededAsync(wanted).ConfigureAwait(true) ||
            Leaving ||
            wanted != RequestedFinalEngine();
    }

    /// <summary>The model a start would use: the saved one, unless the environment names another.</summary>
    private FinalAsrEngine RequestedFinalEngine() =>
        FinalAsrEngineChoices.TryParse(Environment.GetEnvironmentVariable("ENVIOUSWISPR_ASR_ENGINE"), out var engine)
            ? engine
            : _settings.Preferences.Dictation.FinalEngine;

    private async Task<bool> KeepsRunningSpeechModelAsync(FinalAsrEngine wanted) =>
        _transcriptionEngine is not null &&
        _configuredTranscription is { Engine: var running } &&
        running != wanted &&
        await ResolveModelDirectoryAsync(SpeechModels.For(wanted).ModelId).ConfigureAwait(true) is null;

    /// <summary>Warms the model up when it needs it. True when it did the work, so the caller looks again.</summary>
    private async Task<bool> WarmUpSpeechModelIfNeededAsync(FinalAsrEngine engine)
    {
        var token = _startupCancellation.Token;
        try
        {
            await _speechWarmUpGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                return !Leaving && await WarmUpSpeechModelAsync(engine, token).ConfigureAwait(true);
            }
            finally
            {
                _speechWarmUpGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> WarmUpSpeechModelAsync(FinalAsrEngine engine, CancellationToken cancellationToken)
    {
        if (!NeedsWarmUp(engine, _lastHardwareSnapshot))
        {
            return false;
        }

        var hardware = _lastHardwareSnapshot!;
        var modelDirectory = await ResolveModelDirectoryAsync(SpeechModels.For(engine).ModelId).ConfigureAwait(true);
        if (modelDirectory is null)
        {
            return false;
        }

        SetStartupTranscriptionStatus(
            DictationStatus.ColdStart("Getting dictation ready...", $"{SpeechModels.For(engine).Name} is warming up")
                .AboutTheTranscriptionEngine());
        var workerExecutable = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        var selection = CohereRuntimeSelector.Select(hardware);
        RuntimeWorkerTranscriptionEngine Create(RuntimeProviderKind provider) => new(new RuntimeWorkerTranscriptionOptions(
            workerExecutable,
            modelDirectory,
            provider,
            ParakeetModelPack.Quantized,
            provider == RuntimeProviderKind.Cpu ? selection.ProcessorFallbackThreads : selection.ThreadCount,
            CpuFallbackThreads: selection.ProcessorFallbackThreads,
            Engine: engine,
            Logger: _logger));
        RuntimeProviderKind? fastest = null;
        var stamp = WarmUpStamp();
        try
        {
            var clip = await CreateWarmUpClipAsync(cancellationToken).ConfigureAwait(true);
            fastest = await Task.Run(() => SpeechWarmUp.RunAsync(
                clip,
                () => Create(RuntimeProviderKind.Vulkan),
                () => Create(RuntimeProviderKind.Cpu),
                cancellationToken), cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            // Speech synthesis missing, or the worker would not run: the model still starts the ordinary way.
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fastest is { } provider)
        {
            WarmUpLedger.Record(SpeechModels.For(engine).ModelId, stamp, provider);
        }
        else
        {
            _warmUpFailed.Add(engine);
        }

        return true;
    }

    /// <summary>
    /// A few seconds of speech made by Windows itself. It has to be speech: silence never reaches the
    /// part of the model that is slow the first time.
    /// </summary>
    private static async Task<CapturedAudio> CreateWarmUpClipAsync(CancellationToken cancellationToken)
    {
        using var synthesizer = new SpeechSynthesizer();
        using var stream = await synthesizer.SynthesizeTextToStreamAsync(WarmUpSentence).AsTask(cancellationToken);
        var bytes = new byte[checked((int)stream.Size)];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length).AsTask(cancellationToken);
        reader.ReadBytes(bytes);
        return new CapturedAudio(DictationSessionId.Create(), ReadMonoPcm16At16Khz(bytes), SampleRate: 16_000, Channels: 1);
    }

    /// <summary>The samples of a 16-bit PCM wave file, first channel only, at 16 kHz by nearest sample.</summary>
    private static float[] ReadMonoPcm16At16Khz(byte[] wave)
    {
        var channels = 1;
        var rate = 16_000;
        for (var at = 12; at + 8 <= wave.Length;)
        {
            var id = System.Text.Encoding.ASCII.GetString(wave, at, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(at + 4));
            if (id == "fmt " && at + 16 <= wave.Length)
            {
                channels = BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(at + 10));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(at + 12));
            }
            else if (id == "data")
            {
                var frame = 2 * channels;
                var frames = Math.Min(size, wave.Length - at - 8) / frame;
                var samples = new float[(int)((long)frames * 16_000 / rate)];
                for (var i = 0; i < samples.Length; i++)
                {
                    var source = at + 8 + (int)((long)i * rate / 16_000) * frame;
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(source)) / 32768f;
                }

                return samples;
            }

            at += 8 + size + (size & 1);
        }

        throw new InvalidDataException("The synthesized speech holds no audio.");
    }
}
