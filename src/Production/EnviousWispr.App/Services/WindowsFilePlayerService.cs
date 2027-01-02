using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace EnviousWispr.App.Services;

/// <summary>
/// <see cref="IFilePlayer"/> over one Windows <see cref="MediaPlayer"/> that reads the file from disk. What to do is
/// decided by <see cref="FilePlayerRules"/>; this carries it out. Ref: #924.
/// </summary>
internal sealed class WindowsFilePlayerService : IFilePlayer
{
    private readonly DispatcherQueue _window;
    private readonly DispatcherQueueTimer _clock;
    private readonly FilePlayerRules _rules = new();
    private FilePlayerSnapshot _published = FilePlayerSnapshot.Closed;
    private MediaPlayerElement? _picture;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private Action? _stopListening;
    private TaskCompletionSource? _opening;
    private long _generation;
    private bool _disposed;

    public WindowsFilePlayerService(DispatcherQueue window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;
        _clock = window.CreateTimer();
        _clock.Interval = TimeSpan.FromMilliseconds(50);
        _clock.Tick += OnClock;
    }

    public event Action<FilePlayerSnapshot>? StateChanged;

    public event Action? Starting;

    public FilePlayerSnapshot Current => _rules.Snapshot;

    /// <remarks>The task ends when the file is open, cannot be opened, or is no longer wanted.</remarks>
    public async Task OpenAsync(string path, TimeSpan startAt)
    {
        if (_disposed)
        {
            return;
        }

        LetGo();
        var generation = _generation = _rules.Open(startAt);
        var opening = _opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Publish();
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            if (!IsCurrent(generation))
            {
                return;
            }

            Load(file, generation);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            Fail(generation);
        }

        await opening.Task;
    }

    public void Play()
    {
        if (!_rules.Snapshot.IsPlaying)
        {
            Start(_rules.Play);
        }
    }

    public void PlayOnly(IReadOnlyList<(TimeSpan Start, TimeSpan End)> parts) => Start(() => _rules.PlayOnly(parts));

    public void Pause() => Carry(_rules.Pause());

    public void Seek(TimeSpan position) => Carry(_rules.Seek(position));

    public void Skip(TimeSpan by) => Carry(_rules.Skip(by));

    public void SetSpeed(double speed)
    {
        _rules.SetSpeed(speed);
        Attempt(() =>
        {
            if (_player is not null && _rules.Snapshot.IsReady)
            {
                _player.PlaybackSession.PlaybackRate = _rules.Speed;
            }
        });
        Publish();
    }

    public void ShowPictureIn(MediaPlayerElement? element)
    {
        if (ReferenceEquals(element, _picture))
        {
            return;
        }

        _picture?.SetMediaPlayer(null);
        _picture = element;
        if (_player is not null)
        {
            _player.IsVideoFrameServerEnabled = element is null;
            _picture?.SetMediaPlayer(_player);
        }
    }

    public void Close()
    {
        _rules.Close();
        LetGo();
        Publish();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _rules.Close();
        _clock.Tick -= OnClock;
        LetGo();
        _picture = null;
    }

    private void Start(Func<FilePlayerOrder> start)
    {
        if (_disposed || !_rules.AskToStart())
        {
            return;
        }

        // Whoever hears this may stop this player again, for a recording say. Then the start does nothing.
        Starting?.Invoke();
        Carry(start());
    }

    private void Load(StorageFile file, long generation)
    {
        _source = MediaSource.CreateFromStorageFile(file);
        var player = _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            AutoPlay = false,
            // Windows never starts some videos (webm, avi) while nothing takes their pictures. Then this player does.
            IsVideoFrameServerEnabled = _picture is null,
        };
        // The keyboard's media keys would start sound that no other player hears about.
        player.CommandManager.IsEnabled = false;
        Listen(player, generation);
        _picture?.SetMediaPlayer(player);
        player.Source = _source;
    }

    // Every event comes on a media thread. What it means is decided on the window's thread, where the file it
    // belongs to may have been replaced by then.
    private void Listen(MediaPlayer player, long generation)
    {
        var session = player.PlaybackSession;
        TypedEventHandler<MediaPlayer, object> opened = (_, _) => OnWindow(generation, () => Opened(generation));
        TypedEventHandler<MediaPlayer, object> ended = (_, _) =>
        {
            var moves = _rules.Moves;
            OnWindow(generation, () => Carry(_rules.Ended(generation, moves)));
        };
        TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> failed = (_, _) => OnWindow(generation, () => Fail(generation));
        TypedEventHandler<MediaPlaybackSession, object> arrived = (_, _) => OnWindow(generation, () => _rules.SeekCompleted(generation));
        player.MediaOpened += opened;
        player.MediaEnded += ended;
        player.MediaFailed += failed;
        session.SeekCompleted += arrived;
        _stopListening = () =>
        {
            player.MediaOpened -= opened;
            player.MediaEnded -= ended;
            player.MediaFailed -= failed;
            session.SeekCompleted -= arrived;
        };
    }

    private void OnWindow(long generation, Action act) => _window.TryEnqueue(() =>
    {
        if (IsCurrent(generation))
        {
            act();
        }
    });

    private bool IsCurrent(long generation) => !_disposed && _rules.Accepts(generation);

    private void Opened(long generation)
    {
        Attempt(() =>
        {
            if (_player?.PlaybackSession is { } session)
            {
                session.PlaybackRate = _rules.Speed;
                Carry(_rules.Opened(generation, session.NaturalDuration, session.CanSeek, session.NaturalVideoWidth > 0));
            }
        });
        _opening?.TrySetResult();
    }

    private void OnClock(DispatcherQueueTimer sender, object args) => Attempt(() =>
    {
        if (_player is { } player)
        {
            Carry(_rules.Progress(_generation, player.PlaybackSession.Position));
        }
    });

    private void Carry(FilePlayerOrder order)
    {
        Attempt(() =>
        {
            if (_player is not { } player)
            {
                return;
            }

            if (order.Run == false)
            {
                _clock.Stop();
                player.Pause();
            }

            if (order.SeekTo is { } place)
            {
                player.PlaybackSession.Position = place;
            }

            if (order.Run == true)
            {
                player.PlaybackSession.PlaybackRate = _rules.Speed;
                player.Play();
                _clock.Start();
            }
        });
        Publish();
    }

    /// <summary>Media that refuses a call, because the sound device went away say, is media that cannot be played.</summary>
    private void Attempt(Action act)
    {
        var generation = _generation;
        try
        {
            act();
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or
                                          InvalidOperationException or
                                          ArgumentException)
        {
            Fail(generation);
        }
    }

    private void Fail(long generation)
    {
        if (!IsCurrent(generation))
        {
            return;
        }

        _rules.Failed(generation);
        LetGo();
        Publish();
    }

    /// <summary>After this Windows holds nothing of the file, so it can be moved or deleted.</summary>
    private void LetGo()
    {
        _clock.Stop();
        _stopListening?.Invoke();
        _stopListening = null;
        if (_player is { } player)
        {
            _player = null;
            _picture?.SetMediaPlayer(null);
            player.Source = null;
            player.Dispose();
        }

        _source?.Dispose();
        _source = null;
        _opening?.TrySetResult();
        _opening = null;
    }

    private void Publish()
    {
        var now = _rules.Snapshot;
        if (!_disposed && now != _published)
        {
            _published = now;
            StateChanged?.Invoke(now);
        }
    }
}
