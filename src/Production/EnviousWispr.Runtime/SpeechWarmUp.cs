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

public static class SpeechWarmUp
{
    /// <summary>
    /// Transcribes the clip on the graphics card and on the processor and says which was faster, or
    /// null when neither could. Two of each: the first pays the one-time cost, the second is timed.
    /// </summary>
    /// <remarks>
    /// Timing both is what makes a PC whose only graphics is built into the processor choose rightly,
    /// without having to tell the two kinds of card apart. Each engine is disposed before the next starts.
    /// </remarks>
    public static async Task<RuntimeProviderKind?> RunAsync(
        CapturedAudio clip,
        Func<ITranscriptionEngine?> createOnGraphics,
        Func<ITranscriptionEngine> createOnProcessor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(createOnGraphics);
        ArgumentNullException.ThrowIfNull(createOnProcessor);
        var graphics = createOnGraphics();
        var graphicsTime = graphics is null
            ? null
            : await TimeAsync(graphics, clip, cancellationToken).ConfigureAwait(false);
        var processorTime = await TimeAsync(createOnProcessor(), clip, cancellationToken).ConfigureAwait(false);
        return (graphicsTime, processorTime) switch
        {
            (null, null) => null,
            (null, _) => RuntimeProviderKind.Cpu,
            (_, null) => RuntimeProviderKind.Vulkan,
            var (card, processor) => card <= processor ? RuntimeProviderKind.Vulkan : RuntimeProviderKind.Cpu,
        };
    }

    private static async Task<TimeSpan?> TimeAsync(
        ITranscriptionEngine engine,
        CapturedAudio clip,
        CancellationToken cancellationToken)
    {
        try
        {
            var first = await engine.TranscribeAsync(clip, cancellationToken).ConfigureAwait(false);
            if (first.UsedFallback)
            {
                return null;
            }

            var watch = Stopwatch.StartNew();
            var timed = await engine.TranscribeAsync(clip, cancellationToken).ConfigureAwait(false);
            return timed.UsedFallback ? null : watch.Elapsed;
        }
        catch (TranscriptionEngineException)
        {
            return null;
        }
        finally
        {
            if (engine is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
