using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using EnviousWispr.Core.Dictation;

namespace EnviousWispr.Services.Runtime;

/// <summary>How a graphics card did on a clip whose words are known.</summary>
public enum GraphicsCheckResult
{
    Passed,
    WrongWords,
    TooSlow,

    /// <summary>The engine threw, its worker stopped, or it quietly ran somewhere else.</summary>
    Failed,
}

/// <summary>A clip and what is said in it.</summary>
public sealed record KnownSpeech(CapturedAudio Audio, string Words)
{
    private const string Resource = "EnviousWispr.Services.Runtime.GraphicsCheck.known-words.wav";

    /// <summary>The clip the app ships for this; see GraphicsCheck/README.md.</summary>
    public static KnownSpeech Load()
    {
        using var stream = typeof(KnownSpeech).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("The graphics check clip is missing from this build.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return new KnownSpeech(
            new CapturedAudio(DictationSessionId.Create(), Samples(bytes.ToArray()), SampleRate: 16_000, Channels: 1),
            "And so my fellow Americans, ask not what your country can do for you, ask what you can do for your country.");
    }

    /// <summary>The samples of the shipped clip, which is 16 kHz, 16-bit, one channel.</summary>
    private static float[] Samples(byte[] wave)
    {
        for (var at = 12; at + 8 <= wave.Length;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(at + 4));
            if (Encoding.ASCII.GetString(wave, at, 4) == "data")
            {
                var samples = new float[Math.Min(size, wave.Length - at - 8) / 2];
                for (var i = 0; i < samples.Length; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(at + 8 + (i * 2))) / 32768f;
                }

                return samples;
            }

            at += 8 + size + (size & 1);
        }

        throw new InvalidDataException("The graphics check clip holds no audio.");
    }
}

/// <summary>
/// Asks whether a speech engine on a graphics card can be trusted on this PC: the right words, soon
/// enough. It knows no engine by name, so any speech model can be checked the same way.
/// </summary>
/// <remarks>
/// ONLY ONE MAKER'S CARDS CAN BE TRIED BEFORE RELEASE. A driver that returns nonsense, crawls or takes
/// the worker down is found here, on the person's own PC, instead of in their first dictation. Ref: #519.
/// </remarks>
public static class GraphicsSpeechCheck
{
    /// <summary>The first run pays for the driver preparing its programs, so it gets far longer.</summary>
    private static readonly TimeSpan FirstRunLimit = TimeSpan.FromSeconds(90);

    public static async Task<(GraphicsCheckResult Result, TimeSpan Elapsed)> RunAsync(
        ITranscriptionEngine engine,
        KnownSpeech speech,
        TimeSpan limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(speech);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watch = new Stopwatch();
        try
        {
            bounded.CancelAfter(FirstRunLimit);
            var first = await engine.TranscribeAsync(speech.Audio, bounded.Token).ConfigureAwait(false);
            if (Judge(first, speech) is { } early)
            {
                return (early, TimeSpan.Zero);
            }

            bounded.CancelAfter(limit);
            watch.Start();
            var second = await engine.TranscribeAsync(speech.Audio, bounded.Token).ConfigureAwait(false);
            var elapsed = watch.Elapsed;
            return (Judge(second, speech) ?? (elapsed > limit ? GraphicsCheckResult.TooSlow : GraphicsCheckResult.Passed), elapsed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (GraphicsCheckResult.TooSlow, watch.Elapsed);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            return (GraphicsCheckResult.Failed, watch.Elapsed);
        }
    }

    /// <summary>
    /// Whether the text is the words that were said. Capitals and punctuation are ignored, and about one
    /// word in seven may differ, because a sound model can hear a word its own way.
    /// </summary>
    public static bool SaysTheSame(string heard, string said)
    {
        var a = Words(heard);
        var b = Words(said);
        var distance = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            distance[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = distance[0];
            distance[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = distance[j];
                distance[j] = Math.Min(
                    Math.Min(above, distance[j - 1]) + 1,
                    diagonal + (string.Equals(a[i - 1], b[j - 1], StringComparison.Ordinal) ? 0 : 1));
                diagonal = above;
            }
        }

        return distance[b.Length] <= b.Length * 15 / 100;
    }

    private static GraphicsCheckResult? Judge(Transcript transcript, KnownSpeech speech) =>
        transcript.UsedFallback ? GraphicsCheckResult.Failed
        : SaysTheSame(transcript.Text, speech.Words) ? null
        : GraphicsCheckResult.WrongWords;

    private static string[] Words(string text) =>
        new string([.. text.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
