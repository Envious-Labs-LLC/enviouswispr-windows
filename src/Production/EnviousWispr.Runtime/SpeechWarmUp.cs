using System.Diagnostics;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Services.Runtime;

/// <summary>What one warm-up of a speech model found: where it runs best on this PC.</summary>
public sealed record SpeechWarmUpEntry(
    string Stamp,
    RuntimeProviderKind Provider,
    bool Unfinished = false,
    int Failures = 0,
    bool CheckAgain = false,
    double? ProcessorSeconds = null);

/// <summary>
/// Which speech models have been warmed up since the app and the graphics drivers last changed.
/// </summary>
/// <remarks>
/// THE FIRST TAKE ON A GRAPHICS CARD AFTER EITHER CHANGES COSTS 10 TO 18 SECONDS while the driver
/// prepares its programs, so that take is made by the app before a person makes one.
///
/// A CHECK THAT TOOK THE PC OR THE APP DOWN MUST NOT RUN AGAIN, so "started" is written before the card
/// is touched and taken back when the check ends or the app is closed. One still there at a later start
/// means the card never answered: the processor is used until the app or a driver changes. A missing or
/// unreadable file means nothing is warm. Ref: #519.
///
/// ONE FAILED TAKE DOES NOT COST THE CARD. A laptop can lose its graphics device after sleep or a driver
/// restart and have it back a moment later. A card that passed and then fails is left alone until the app
/// restarts, then checked again; the processor is recorded only when it fails a second time. Ref: #521.
/// </remarks>
public sealed class SpeechWarmUpLedger(string path)
{
    private readonly Lock _gate = new();

    // Kept beside the file so a disk that refuses the write does not warm up again and again.
    private readonly Dictionary<string, SpeechWarmUpEntry?> _recordedThisRun = new(StringComparer.Ordinal);

    // Cards that failed a take in this run: the processor until the app restarts.
    private readonly HashSet<string> _setAside = new(StringComparer.Ordinal);

    // The checks this run has under way, which are not yet failures.
    private readonly HashSet<string> _underWay = new(StringComparer.Ordinal);

    // What each check under way replaced, put back if the check is given up.
    private readonly Dictionary<string, SpeechWarmUpEntry?> _before = new(StringComparer.Ordinal);

    public RuntimeProviderKind? ProviderFor(string modelId, string stamp)
    {
        lock (_gate)
        {
            var entry = Entry(modelId, stamp);
            if (entry is null || (entry.Unfinished && _underWay.Contains(modelId)))
            {
                return null;
            }

            if (_setAside.Contains(modelId))
            {
                return RuntimeProviderKind.Cpu;
            }

            // Failed once in an earlier run: not known again until a check has ended.
            return entry.CheckAgain ? null : entry.Provider;
        }
    }

    /// <summary>Writes "started" before the graphics card is touched.</summary>
    public void Begin(string modelId, string stamp)
    {
        lock (_gate)
        {
            _underWay.Add(modelId);
            var before = Entry(modelId, stamp);
            _before[modelId] = before;
            var failures = before?.Failures ?? 0;
            Write(modelId, new SpeechWarmUpEntry(stamp, RuntimeProviderKind.Cpu, Unfinished: true, failures));
        }
    }

    /// <summary>A check given up on purpose, by closing the app or by dictating: it is as if it never began.</summary>
    public void Abandon()
    {
        lock (_gate)
        {
            foreach (var modelId in _underWay.ToArray())
            {
                _underWay.Remove(modelId);
                Write(modelId, _before.GetValueOrDefault(modelId));
            }
        }
    }

    /// <summary>
    /// True once, when an earlier run started this check and never ended it; the card then counts as
    /// failed for this stamp.
    /// </summary>
    public bool TakeUnfinished(string modelId, string stamp)
    {
        lock (_gate)
        {
            if (_underWay.Contains(modelId) || Entry(modelId, stamp) is not { Unfinished: true } entry)
            {
                return false;
            }

            Write(modelId, entry with { Unfinished = false });
            return true;
        }
    }

    public void Record(string modelId, string stamp, RuntimeProviderKind provider)
    {
        lock (_gate)
        {
            _underWay.Remove(modelId);
            var failures = Entry(modelId, stamp)?.Failures ?? 0;
            Write(modelId, new SpeechWarmUpEntry(stamp, provider, Failures: failures));
        }
    }

    /// <summary>A card that had passed failed to start or failed a take.</summary>
    public void RecordCardFailure(string modelId, string stamp)
    {
        lock (_gate)
        {
            if (_setAside.Contains(modelId) ||
                Entry(modelId, stamp) is not { } entry ||
                entry.Provider == RuntimeProviderKind.Cpu)
            {
                return;
            }

            _setAside.Add(modelId);
            var failures = entry.Failures + 1;
            Write(modelId, entry with
            {
                Failures = failures,
                Provider = failures > 1 ? RuntimeProviderKind.Cpu : entry.Provider,
                CheckAgain = failures == 1,
            });
        }
    }

    /// <summary>
    /// How long this PC's processor took on the known clip for that model, or null when it has not been
    /// timed since the app and drivers last changed. It says nothing about the card. Ref: #549.
    /// </summary>
    public TimeSpan? ProcessorTimeFor(string modelId, string stamp)
    {
        lock (_gate)
        {
            return Entry(ProcessorKey(modelId), stamp)?.ProcessorSeconds is { } seconds
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }
    }

    public void RecordProcessorTime(string modelId, string stamp, TimeSpan took)
    {
        lock (_gate)
        {
            Write(ProcessorKey(modelId), new SpeechWarmUpEntry(
                stamp, RuntimeProviderKind.Cpu, ProcessorSeconds: took.TotalSeconds));
        }
    }

    // Kept apart from the model's own entry: a time alone must not read as a checked card.
    private static string ProcessorKey(string modelId) => $"{modelId}#processor";

    private SpeechWarmUpEntry? Entry(string modelId, string stamp)
    {
        var entry = _recordedThisRun.TryGetValue(modelId, out var recorded)
            ? recorded
            : Read().GetValueOrDefault(modelId);
        return string.Equals(entry?.Stamp, stamp, StringComparison.Ordinal) ? entry : null;
    }

    private void Write(string modelId, SpeechWarmUpEntry? entry)
    {
        var entries = Read();
        _recordedThisRun[modelId] = entry;
        if (entry is null)
        {
            entries.Remove(modelId);
        }
        else
        {
            entries[modelId] = entry;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(entries));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not recorded, so the next start warms up again.
        }
    }

    private Dictionary<string, SpeechWarmUpEntry> Read()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, SpeechWarmUpEntry>>(File.ReadAllBytes(path)) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}

/// <summary>Where a model should run here, how the card's check went, and the processor's time when it was asked.</summary>
public sealed record SpeechWarmUpVerdict(
    RuntimeProviderKind Provider,
    GraphicsCheckResult Card,
    bool Raced = false,
    TimeSpan? ProcessorTime = null);

public static class SpeechWarmUp
{
    /// <summary>
    /// Checks the graphics card on known speech. A card quicker than <paramref name="quickEnough"/> is
    /// used; a slower one that still passes is raced against the processor; one that fails is left alone.
    /// </summary>
    /// <remarks>
    /// Racing the slow ones is what makes a PC whose only graphics is built into the processor choose
    /// rightly, without having to tell the two kinds of card apart. Each engine is disposed before the
    /// next starts.
    ///
    /// <paramref name="cardMustTakeUnder"/> is the share of the processor's time a raced card has to beat.
    /// </remarks>
    public static async Task<SpeechWarmUpVerdict> RunAsync(
        KnownSpeech speech,
        TimeSpan quickEnough,
        TimeSpan cardLimit,
        Func<ITranscriptionEngine> createOnGraphics,
        Func<ITranscriptionEngine> createOnProcessor,
        CancellationToken cancellationToken,
        double cardMustTakeUnder = 1.0)
    {
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(createOnGraphics);
        ArgumentNullException.ThrowIfNull(createOnProcessor);
        var card = createOnGraphics();
        GraphicsCheckResult result;
        TimeSpan cardTime;
        try
        {
            (result, cardTime) = await GraphicsSpeechCheck.RunAsync(card, speech, cardLimit, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await DisposeAsync(card).ConfigureAwait(false);
        }

        if (result != GraphicsCheckResult.Passed)
        {
            return new SpeechWarmUpVerdict(RuntimeProviderKind.Cpu, result);
        }

        if (cardTime < quickEnough)
        {
            return new SpeechWarmUpVerdict(RuntimeProviderKind.Vulkan, result);
        }

        var processorTime = await TimeAsync(createOnProcessor(), speech.Audio, cancellationToken).ConfigureAwait(false);
        return new SpeechWarmUpVerdict(
            cardTime > processorTime * cardMustTakeUnder ? RuntimeProviderKind.Cpu : RuntimeProviderKind.Vulkan,
            result,
            Raced: true,
            processorTime);
    }

    /// <summary>
    /// Whether a check's answer is about the card. A quick pass is, whatever the memory; anything else
    /// from a card with no room for the model is not, and is not to be kept. Ref: #549.
    /// </summary>
    public static bool VerdictStands(SpeechWarmUpVerdict verdict, GraphicsMemoryFit memoryAfter)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return IsQuickPass(verdict) || memoryAfter != GraphicsMemoryFit.DoesNotFit;
    }

    /// <summary>The card was quick enough that it was never raced, so nothing else on the PC can have decided it.</summary>
    private static bool IsQuickPass(SpeechWarmUpVerdict? verdict) =>
        verdict is { Card: GraphicsCheckResult.Passed, Raced: false, Provider: RuntimeProviderKind.Vulkan };

    /// <summary>The processor's time on the clip, after one take to settle in. Null when it could not.</summary>
    public static Task<TimeSpan?> TimeProcessorAsync(
        Func<ITranscriptionEngine> createOnProcessor,
        CapturedAudio clip,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createOnProcessor);
        ArgumentNullException.ThrowIfNull(clip);
        return TimeAsync(createOnProcessor(), clip, cancellationToken);
    }

    /// <summary>
    /// Runs a check only while nothing wants the PC's speech engine, and gives it up as soon as something
    /// does or <paramref name="stop"/> asks for it. Null when the check did not run or was given up: it
    /// says nothing about the card and is to be asked for again.
    /// </summary>
    /// <remarks>
    /// A check never slows the words a person is waiting for, and a timing that shared the PC is not a
    /// timing. A card that was quick anyway keeps its answer. <paramref name="wanted"/> is asked on the
    /// caller's context, about five times a second. Ref: #521.
    /// </remarks>
    public static async Task<SpeechWarmUpVerdict?> RunWhileFreeAsync(
        Func<CancellationToken, Task<SpeechWarmUpVerdict>> run,
        Func<bool> wanted,
        CancellationTokenSource stop,
        CancellationToken closing)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(stop);
        closing.ThrowIfCancellationRequested();
        if (wanted() || stop.IsCancellationRequested)
        {
            return null;
        }

        using var check = CancellationTokenSource.CreateLinkedTokenSource(closing, stop.Token);
        var running = run(check.Token);
        var interrupted = false;
        while (!running.IsCompleted)
        {
            if (!interrupted && (wanted() || check.IsCancellationRequested))
            {
                interrupted = true;
                await check.CancelAsync().ConfigureAwait(true);
            }

            _ = await Task.WhenAny(running, Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None))
                .ConfigureAwait(true);
        }

        SpeechWarmUpVerdict? verdict = null;
        try
        {
            verdict = await running.ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
        }

        closing.ThrowIfCancellationRequested();
        return IsQuickPass(verdict) || (!interrupted && !wanted() && !stop.IsCancellationRequested) ? verdict : null;
    }

    private static async Task<TimeSpan?> TimeAsync(
        ITranscriptionEngine engine,
        CapturedAudio clip,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await engine.TranscribeAsync(clip, cancellationToken).ConfigureAwait(false);
            var watch = Stopwatch.StartNew();
            _ = await engine.TranscribeAsync(clip, cancellationToken).ConfigureAwait(false);
            return watch.Elapsed;
        }
        catch (TranscriptionEngineException)
        {
            return null;
        }
        finally
        {
            await DisposeAsync(engine).ConfigureAwait(false);
        }
    }

    private static ValueTask DisposeAsync(ITranscriptionEngine engine) =>
        engine is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
}
