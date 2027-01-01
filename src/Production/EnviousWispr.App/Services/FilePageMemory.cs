using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.App.Services;

/// <summary>
/// What the Transcribe a File page remembers on this PC: how long each speech model took on its last completed run,
/// and whether the picture is hidden. Lengths and one choice, never a file name. It is not part of a saved profile,
/// because the pace belongs to this PC. Ref: #924.
/// </summary>
internal sealed class FilePageMemory
{
    public const string FileName = "transcribe-file-page.json";

    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly string _path;
    private readonly Dictionary<FinalAsrEngine, FilePaceSample> _paces = [];

    /// <summary>Reads what was saved. A file that is missing or damaged is the same as nothing remembered.</summary>
    public FilePageMemory(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, FilePageMemory.FileName);
        try
        {
            if (JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path), Options) is not { } saved)
            {
                return;
            }

            foreach (var pace in saved.Paces ?? [])
            {
                if (pace is not null && Enum.IsDefined(pace.Engine) && pace.Audio > TimeSpan.Zero && pace.Transcribing > TimeSpan.Zero &&
                    pace.FindingSpeakers >= TimeSpan.Zero && !(pace.Polishing < TimeSpan.Zero))
                {
                    _paces[pace.Engine] = pace;
                }
            }

            IsVideoHidden = saved.IsVideoHidden;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    public bool IsVideoHidden { get; private set; }

    public FilePaceSample? PaceOf(FinalAsrEngine engine) => _paces.GetValueOrDefault(engine);

    /// <summary>Keeps one sample per model. A run without AI polish keeps the polish time measured earlier, for the same length of recording.</summary>
    public void Remember(FilePaceSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (sample.Polishing is null && PaceOf(sample.Engine) is { Polishing: { } polishing } earlier)
        {
            sample = sample with { Polishing = polishing * (sample.Audio / earlier.Audio) };
        }

        _paces[sample.Engine] = sample;
        Save();
    }

    public void RememberVideoHidden(bool hidden)
    {
        IsVideoHidden = hidden;
        Save();
    }

    // Written beside the old file and moved over it, so a crash never leaves half a file.
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var half = _path + ".new";
            File.WriteAllText(half, JsonSerializer.Serialize(new Saved([.. _paces.Values], IsVideoHidden), Options));
            File.Move(half, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The choice still holds until the app closes.
        }
    }

    private sealed record Saved(List<FilePaceSample?>? Paces, bool IsVideoHidden);
}
