namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// One small model that loads in the background, once, and stays in memory until it is released. A failed load
/// stays failed for this run. A port of the macOS <c>BackgroundModel</c>.
/// </summary>
internal sealed class BackgroundModel<T> : IDisposable where T : class, IDisposable
{
    private readonly Func<T> _load;
    private readonly Func<bool> _isPresent;
    private readonly Func<Exception, string> _reason;
    private readonly Action<string>? _unavailable;
    private readonly object _sync = new();
    private Task<T?>? _loading;
    private bool _disposed;

    /// <param name="isPresent">Whether the files of the model are there.</param>
    /// <param name="reason">The name of a failed load, never with any words in it.</param>
    /// <param name="unavailable">Told once why the model cannot be used.</param>
    public BackgroundModel(Func<T> load, Func<bool> isPresent, Func<Exception, string> reason, Action<string>? unavailable)
    {
        _load = load;
        _isPresent = isPresent;
        _reason = reason;
        _unavailable = unavailable;
    }

    /// <summary>Whether the model can still answer: its files are there and no load of it has failed.</summary>
    public bool CanAnswer
    {
        get
        {
            lock (_sync)
            {
                if (_disposed || _loading is { IsCompletedSuccessfully: true, Result: null })
                {
                    return false;
                }
            }

            return _isPresent();
        }
    }

    /// <summary>Starts loading in the background and returns at once. Call it as often as you like.</summary>
    public void Prepare()
    {
        if (_isPresent())
        {
            _ = Loading();
        }
    }

    /// <summary>The load, started if it was not. Gives null when the model cannot be used.</summary>
    public Task<T?> Loading()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromResult<T?>(null);
            }

            return _loading ??= Task.Run(Load);
        }
    }

    /// <summary>Drops the model; the next question loads it again. A failed load stays failed.</summary>
    public void Release()
    {
        Task<T?>? dropped;
        lock (_sync)
        {
            if (_loading is null or { IsCompletedSuccessfully: true, Result: null })
            {
                return;
            }

            dropped = _loading;
            _loading = null;
        }

        DisposeWhenLoaded(dropped);
    }

    public void Dispose()
    {
        Task<T?>? dropped;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            dropped = _loading;
            _loading = null;
        }

        if (dropped is not null)
        {
            DisposeWhenLoaded(dropped);
        }
    }

    private static void DisposeWhenLoaded(Task<T?> loading) => _ = loading.ContinueWith(
        static loaded => loaded.Result?.Dispose(),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnRanToCompletion,
        TaskScheduler.Default);

    private T? Load()
    {
        try
        {
            return _load();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _unavailable?.Invoke(_reason(exception));
        }

        return null;
    }
}
