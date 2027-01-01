using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Services;

/// <summary>Plays the file on the Transcribe a File page from where it lies, sound and picture. Used on the window's thread. Ref: #924.</summary>
internal interface IFilePlayer : IDisposable
{
    /// <summary>Raised on the window's thread.</summary>
    event Action<FilePlayerSnapshot>? StateChanged;

    /// <summary>Raised just before sound starts, so every other player stops.</summary>
    event Action? Starting;

    FilePlayerSnapshot Current { get; }

    /// <summary>Opens a file, paused. A later call, or <see cref="Close"/>, ends an open still under way.</summary>
    Task OpenAsync(string path, TimeSpan startAt);

    void Play();

    /// <summary>Plays only these parts, in order, then pauses: one speaker's turns.</summary>
    void PlayOnly(IReadOnlyList<(TimeSpan Start, TimeSpan End)> parts);

    /// <summary>Also takes back a start that has not been heard yet.</summary>
    void Pause();

    void Seek(TimeSpan position);

    void Skip(TimeSpan by);

    void SetSpeed(double speed);

    /// <summary>Shows the picture in this element, or nowhere.</summary>
    void ShowPictureIn(MediaPlayerElement? element);

    /// <summary>Lets go of the file.</summary>
    void Close();
}
