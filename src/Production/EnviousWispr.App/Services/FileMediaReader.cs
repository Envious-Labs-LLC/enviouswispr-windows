using System.Runtime.InteropServices;
using EnviousWispr.Audio;
using EnviousWispr.Presentation.TranscribeFile;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage;

namespace EnviousWispr.App.Services;

/// <summary>What a picked file says about itself, and the shape of its sound. Nothing here runs on the window's thread. Ref: #924.</summary>
internal static class FileMediaReader
{
    /// <summary>The file's facts; what Windows cannot say is null. Null for a file that is not there or cannot be read.</summary>
    public static Task<TranscribeFileMedia?> ReadFactsAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadFactsCoreAsync(path, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Loudness from 0 to 1 in equal steps of time, for <c>FileWaveformView</c>. Reads the whole file in pieces and
    /// keeps none of them. Null when Windows cannot read its sound.
    /// </summary>
    public static Task<IReadOnlyList<float>?> ReadPeaksAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadPeaks(path, cancellationToken), cancellationToken);
    }

    private static async Task<TranscribeFileMedia?> ReadFactsCoreAsync(string path, CancellationToken cancellationToken)
    {
        string name;
        long bytes;
        try
        {
            var file = new FileInfo(path);
            name = file.Name;
            bytes = file.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var facts = new TranscribeFileMedia(path, name, bytes, Duration: null, Codec: null, SampleRate: null, Channels: null, HasVideo: false);
        try
        {
            var stored = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(cancellationToken).ConfigureAwait(false);
            using var source = MediaSource.CreateFromStorageFile(stored);
            var item = new MediaPlaybackItem(source);
            await source.OpenAsync().AsTask(cancellationToken).ConfigureAwait(false);
            facts = facts with
            {
                Duration = source.Duration is { } length && length > TimeSpan.Zero ? length : null,
                HasVideo = item.VideoTracks.Count > 0,
            };
            if (item.AudioTracks.Count > 0)
            {
                var sound = item.AudioTracks[0].GetEncodingProperties();
                facts = facts with
                {
                    Codec = CodecName(sound),
                    SampleRate = sound.SampleRate > 0 ? (int)sound.SampleRate : null,
                    Channels = sound.ChannelCount > 0 ? (int)sound.ChannelCount : null,
                };
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            // Windows has no reader for it, or it is damaged. What is known so far is still true.
        }

        return facts;
    }

    private static IReadOnlyList<float>? ReadPeaks(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var source = AudioFileSource.TryOpen(path, out _);
            if (source is null)
            {
                return null;
            }

            var shape = new SoundShape();
            var piece = new float[AudioFileSource.SampleRate];
            int read;
            while ((read = source.Read(piece)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                shape.Add(piece.AsSpan(0, read));
            }

            return shape.Levels();
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException or
                                          IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The format's everyday name, or null for one Windows only knows by a number.</summary>
    private static string? CodecName(AudioEncodingProperties sound) => sound.Subtype?.ToUpperInvariant() switch
    {
        null or "" => null,
        "PCM" or "FLOAT" => "PCM",
        "AAC" or "AACADTS" or "AACHDCP" or "AACADTSHDCP" => "AAC",
        "MPEG" => "MP2",
        "AC3" or "AC3SPDIF" or "AC3HDCP" => "AC-3",
        "EAC3" => "E-AC-3",
        "WMA8" or "WMA9" or "WMAUDIOV8" or "WMAUDIOV9" or "WMAUDIO_LOSSLESS" => "WMA",
        "OPUS" => "Opus",
        "VORBIS" => "Vorbis",
        var other when other.Length > 8 || other.StartsWith('{') => null,
        var other => other,
    };
}
