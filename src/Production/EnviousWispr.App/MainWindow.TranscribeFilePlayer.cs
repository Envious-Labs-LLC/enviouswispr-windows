using EnviousWispr.App.Pages;
using EnviousWispr.App.Services;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml.Media.Imaging;

namespace EnviousWispr.App;

/// <summary>The one player of the Transcribe a File page, and the pictures of the file it plays. Ref: #924.</summary>
/// <remarks>It holds the file only while the page that plays it is open, and comes back paused where it was.</remarks>
public sealed partial class MainWindow
{
    private WindowsFilePlayerService? _filePlayer;
    private TranscribeFileMedia? _filePlaying;
    private TimeSpan _filePosition;
    private bool _isFilePageOpen;

    private void AttachFilePlayer(TranscribeFilePageView page)
    {
        _filePlayer = new WindowsFilePlayerService(DispatcherQueue);
        _filePlayer.Starting += () =>
        {
            // One sound at a time, and none into a dictation that is being recorded.
            _audioPlayback.Stop();
            (_displayedResultJourney ?? _fileImportJourney)?.NoteAudioPlayed();
            if (_dictationActive)
            {
                _filePlayer.Pause();
            }
        };
        page.SetupStep.AttachPlayer(_filePlayer);
        page.DoneStep.IsVideoHidden = FileMemory.IsVideoHidden;
        page.DoneStep.AttachPlayer(_filePlayer);
    }

    /// <summary>Opens the file while a step with a player is on screen, and lets go of it otherwise.</summary>
    private void SyncFilePlayer()
    {
        var wanted = _isFilePageOpen && !_shuttingDownProductWindows && _transcribeFileUatMock is null &&
            _filePage.Step is TranscribeFileStep.SetUp or TranscribeFileStep.Done
            ? _fileMedia
            : null;
        if (ReferenceEquals(wanted, _filePlaying) || _filePlayer is not { } player)
        {
            return;
        }

        CloseFilePlayer(forget: false);
        if (wanted is not null)
        {
            _filePlaying = wanted;
            _ = player.OpenAsync(wanted.Path, _filePosition);
        }
    }

    private void CloseFilePlayer(bool forget)
    {
        if (_filePlayer is { } player && _filePlaying is not null)
        {
            _filePosition = player.Current.Position;
            _filePlaying = null;
            player.Close();
        }

        if (forget)
        {
            _filePosition = TimeSpan.Zero;
        }
    }

    /// <summary>The bars and the video's still. They arrive when they are read; the page never waits for them.</summary>
    private async Task ReadFilePictureAsync(TranscribeFileMedia media, CancellationToken cancellationToken)
    {
        if (media.HasVideo)
        {
            _ = ReadFileStillAsync(media, cancellationToken);
        }

        try
        {
            var peaks = await FileMediaReader.ReadPeaksAsync(media.Path, cancellationToken).ConfigureAwait(true);
            if (!cancellationToken.IsCancellationRequested && ReferenceEquals(media, _fileMedia))
            {
                TranscribeFileView?.SetupStep.SetPeaks(peaks);
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // The flat line stays. The file is still good to transcribe.
        }
    }

    private async Task ReadFileStillAsync(TranscribeFileMedia media, CancellationToken cancellationToken)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(media.Path);
            using var still = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.VideosView, 400);
            if (still is null || still.Type != Windows.Storage.FileProperties.ThumbnailType.Image)
            {
                return;
            }

            var image = new BitmapImage();
            await image.SetSourceAsync(still);
            if (!cancellationToken.IsCancellationRequested && ReferenceEquals(media, _fileMedia))
            {
                TranscribeFileView?.SetupStep.SetStill(image);
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // The sound picture stays in its place.
        }
    }
}
