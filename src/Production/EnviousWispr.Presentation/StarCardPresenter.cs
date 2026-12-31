using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Presentation;

/// <summary>What the star card needs from the app around it.</summary>
/// <param name="IsSetupComplete">Setup is done and its pages are not on screen, so a practice take does not count.</param>
/// <param name="IsDictationActive">A dictation is running or being finished.</param>
/// <param name="CountWords">Words in one dictation, by the system's word rules.</param>
/// <param name="SavedWords">Words in the dictations History holds; null when it cannot be read. Off the screen's thread.</param>
/// <param name="TryShow">
/// Draws the card and returns true only when the pill is free and takes it. It calls <c>spend</c> after it knows
/// that and before it draws, and draws nothing when <c>spend</c> says no.
/// </param>
/// <param name="IsCardUp">The card is on the pill now.</param>
/// <param name="CloseCard">Takes the card down; false when it was no longer there.</param>
/// <param name="AnimationsEnabled">Windows shows animations.</param>
/// <param name="OpenPage">Opens an address in the browser.</param>
public sealed record StarCardHost(
    Func<bool> IsSetupComplete,
    Func<bool> IsMeetingRecording,
    Func<bool> IsDictationActive,
    Func<string, int> CountWords,
    Func<CancellationToken, Task<long?>> SavedWords,
    Func<long, Func<bool>, bool> TryShow,
    Func<bool> IsCardUp,
    Func<bool> CloseCard,
    Func<bool> AnimationsEnabled,
    Func<Uri, Task> OpenPage);

/// <summary>
/// Decides when the one-time GitHub star card shows and handles its answer, as on the Mac. Called on the screen's
/// thread. It shows at most one time, and "shown" is saved before the card is drawn. Ref: #845.
/// </summary>
public sealed class StarCardPresenter : IDisposable
{
    /// <summary>A warning about the dictation takes the pill just after it, so the card asks later.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(1200);

    /// <summary>A notice about the same dictation can hold the pill; the longest leaves by itself after 8 s.</summary>
    public static readonly TimeSpan RetryTime = TimeSpan.FromMilliseconds(500);

    public const int Tries = 20;

    /// <summary>How long "Thank you!" stays before the browser comes forward.</summary>
    public static readonly TimeSpan ThanksTime = TimeSpan.FromMilliseconds(950);

    private readonly IStarCardStore _store;
    private readonly StarCardHost _host;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private StarCardRecord? _record;
    private DateTimeOffset? _recordingStartedAt;
    private CancellationTokenSource? _attempt;
    private CancellationTokenSource? _opening;

    public StarCardPresenter(
        IStarCardStore store,
        StarCardHost host,
        TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(clock);
        _store = store;
        _host = host;
        _clock = clock;
        _wait = wait ?? ((delay, token) => Task.Delay(delay, token));
    }

    /// <summary>The offer in progress, for a test to wait on.</summary>
    public Task Attempt { get; private set; } = Task.CompletedTask;

    /// <summary>The opening of the page in progress, for a test to wait on.</summary>
    public Task Opening { get; private set; } = Task.CompletedTask;

    /// <summary>The first start with this card: remember whether setup was already done.</summary>
    public void Begin(bool isSetupComplete)
    {
        _record = _store.Read();
        if (_record is null)
        {
            _record = new StarCardRecord(new StarCardProgress(isSetupComplete));
            _ = _store.Write(_record);
        }
    }

    /// <summary>One dictation that reached the person: pasted or copied.</summary>
    public void DictationCompleted(string text)
    {
        if (_record is not { Outcome: null } record || !_host.IsSetupComplete())
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var (progress, mayShow) = StarCardRules.Count(
            record.Progress,
            WordsIn(text),
            _recordingStartedAt ?? now,
            now,
            _clock.LocalTimeZone);
        _record = record with { Progress = progress };
        _ = _store.Write(_record);
        if (!mayShow)
        {
            return;
        }

        Cancel(ref _attempt);
        _attempt = new CancellationTokenSource();
        Attempt = OfferAsync(_attempt.Token);
    }

    // This runs right after a dictation, where a fault would close the app: a count for a card is never worth that.
    private int WordsIn(string text)
    {
        try
        {
            return _host.CountWords(text);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return 0;
        }
    }

    /// <summary>A new recording ends everything the card still wanted to do.</summary>
    public void RecordingStarted()
    {
        _recordingStartedAt = _clock.GetUtcNow();
        Stop();
    }

    public void Stop()
    {
        Cancel(ref _attempt);
        Cancel(ref _opening);
    }

    public void Dispose() => Stop();

    private static void Cancel(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    /// <summary>"Star on GitHub".</summary>
    public void Star()
    {
        if (!Answer(StarCardOutcome.Star))
        {
            return;
        }

        _opening = new CancellationTokenSource();
        Opening = OpenAsync(_opening.Token);
    }

    /// <summary>"No thanks".</summary>
    public void NoThanks()
    {
        if (Answer(StarCardOutcome.NoThanks))
        {
            _ = _host.CloseCard();
        }
    }

    // The card is answered once: only a shown, unanswered card takes an answer.
    private bool Answer(StarCardOutcome outcome)
    {
        if (_record is not { Outcome: StarCardOutcome.Shown } record)
        {
            return false;
        }

        _record = record with { Outcome = outcome };
        _ = _store.Write(_record);
        return true;
    }

    private async Task OfferAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _wait(SettleTime, cancellationToken);
            if (cancellationToken.IsCancellationRequested || _host.IsMeetingRecording())
            {
                return;
            }

            var saved = await _host.SavedWords(cancellationToken);
            for (var attempt = 0; attempt < Tries; attempt++)
            {
                if (cancellationToken.IsCancellationRequested || _record is not { Outcome: null } record)
                {
                    return;
                }

                // Nothing to show is not a showing: the next dictation may ask again.
                var words = Math.Max(saved ?? 0, record.Progress.Words);
                if (words <= 0 || _host.TryShow(words, Spend))
                {
                    return;
                }

                await _wait(RetryTime, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // A new recording came first; the next dictation may ask again.
        }
    }

    // Saved before the draw: a crash between the two costs the showing and never repeats it.
    private bool Spend()
    {
        if (_record is not { Outcome: null } record || !_host.IsSetupComplete() ||
            _host.IsMeetingRecording() || _host.IsDictationActive())
        {
            return false;
        }

        var spent = record with { Outcome = StarCardOutcome.Shown };
        if (!_store.Write(spent))
        {
            return false;
        }

        _record = spent;
        return true;
    }

    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Chosen from the tray menu the card is already gone, and there is nothing to thank on.
            if (_host.IsCardUp())
            {
                if (_host.AnimationsEnabled())
                {
                    await _wait(ThanksTime, cancellationToken);
                }

                if (cancellationToken.IsCancellationRequested || !_host.CloseCard())
                {
                    return;
                }
            }

            // A browser that came forward during a dictation would take the place its words must go to.
            if (!_host.IsDictationActive())
            {
                await _host.OpenPage(StarCardCopy.Page);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
