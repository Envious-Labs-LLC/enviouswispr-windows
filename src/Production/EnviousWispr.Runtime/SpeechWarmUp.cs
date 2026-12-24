using System.Diagnostics;
using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Services.Runtime;

/// <summary>What one warm-up of a speech model found: where it runs best on this PC.</summary>
public sealed record SpeechWarmUpEntry(string Stamp, RuntimeProviderKind Provider);

/// <summary>
/// Which speech models have been warmed up since the app and the graphics drivers last changed.
/// </summary>
/// <remarks>
/// THE FIRST TAKE ON A GRAPHICS CARD AFTER EITHER CHANGES COSTS 10 TO 18 SECONDS while the driver
/// prepares its programs, so that take is made by the app before a person makes one. The record is
/// written only after a warm-up finished: one cut short by closing the app leaves nothing, and the
/// next start does it again. A missing or unreadable file means nothing is warm. Ref: #519.
/// </remarks>
public sealed class SpeechWarmUpLedger(string path)
{
    private readonly Lock _gate = new();

    // Kept beside the file so a disk that refuses the write does not warm up again and again.
    private readonly Dictionary<string, SpeechWarmUpEntry> _recordedThisRun = new(StringComparer.Ordinal);

    public RuntimeProviderKind? ProviderFor(string modelId, string stamp)
    {
        lock (_gate)
        {
            var entry = _recordedThisRun.GetValueOrDefault(modelId) ?? Read().GetValueOrDefault(modelId);
            return string.Equals(entry?.Stamp, stamp, StringComparison.Ordinal) ? entry?.Provider : null;
        }
    }

    public void Record(string modelId, string stamp, RuntimeProviderKind provider)
    {
        lock (_gate)
        {
            var entries = Read();
            entries[modelId] = _recordedThisRun[modelId] = new SpeechWarmUpEntry(stamp, provider);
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

/// <summary>Where a model should run here, and how the card's check went.</summary>
public sealed record SpeechWarmUpVerdict(RuntimeProviderKind Provider, GraphicsCheckResult Card);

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
    /// </remarks>
    public static async Task<SpeechWarmUpVerdict> RunAsync(
        KnownSpeech speech,
        TimeSpan quickEnough,
        TimeSpan cardLimit,
        Func<ITranscriptionEngine> createOnGraphics,
        Func<ITranscriptionEngine> createOnProcessor,
        CancellationToken cancellationToken)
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
            processorTime < cardTime ? RuntimeProviderKind.Cpu : RuntimeProviderKind.Vulkan,
            result);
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
