namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>What a tick of the player changes in the transcript.</summary>
/// <param name="Left">The line that was playing, or -1.</param>
/// <param name="Entered">The line that plays now, or -1.</param>
/// <param name="Scroll">Whether the transcript moves to <paramref name="Entered"/>.</param>
public readonly record struct FileTranscriptMove(int Left, int Entered, bool Scroll);

/// <summary>
/// Which line is being played, and whether the transcript follows it. Scrolling by hand while it plays stops the
/// following, until the person asks for it again or playing starts anew.
/// </summary>
public sealed class FileTranscriptFollow
{
    private bool _playing;
    private bool _away;

    /// <summary>The line being played or paused in, or -1.</summary>
    public int Active { get; private set; } = -1;

    /// <summary>The person scrolled away from what is playing.</summary>
    public bool OffersReturn => _playing && _away;

    public FileTranscriptMove Update(IReadOnlyList<FileTranscriptLine> lines, FilePlayerSnapshot now)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(now);
        var starts = now.IsPlaying && !_playing;
        _playing = now.IsPlaying;
        if (starts)
        {
            _away = false;
        }

        var left = Active;
        // A recording nobody has started has no line of its own.
        Active = now.IsReady && (now.IsPlaying || now.Position > TimeSpan.Zero)
            ? FileTranscriptLines.LineAt(lines, now.Position)
            : -1;
        return new(left, Active, _playing && !_away && Active >= 0 && (starts || left != Active));
    }

    /// <summary>The person moved the transcript. Before Play there is nothing to scroll away from.</summary>
    public void ScrolledByHand() => _away |= _playing;

    /// <summary>Follows again. The line to go to, or -1.</summary>
    public int Return()
    {
        _away = false;
        return Active;
    }

    /// <summary>Another transcript is shown.</summary>
    public void Reset()
    {
        Active = -1;
        _playing = false;
        _away = false;
    }
}
