namespace EnviousWispr.LLM;

/// <summary>
/// The installed model file a server start waits for: looked up once, shared, and remembered only when
/// the file is there.
/// </summary>
/// <remarks>
/// THE LOOKUP OUTLIVES WHOEVER ASKED FOR IT. It verifies a large file on disk, so a key press that cancels
/// a warm-up must not throw that work away; the caller's token ends its wait and nothing else.
/// </remarks>
public sealed class ModelFileResolution(
    Func<CancellationToken, Task<string>> resolve,
    CancellationToken lifetime)
{
    private readonly Lock _lock = new();
    private Task<string>? _lookup;

    /// <summary>The model file, starting a lookup unless one is running or has already found the file.</summary>
    public Task<string> GetAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_lookup is null ||
                _lookup.IsFaulted ||
                _lookup.IsCanceled ||
                (_lookup.IsCompletedSuccessfully && !File.Exists(_lookup.Result)))
            {
                _lookup = Task.Run(() => resolve(lifetime), lifetime);
            }

            return _lookup.WaitAsync(cancellationToken);
        }
    }

    /// <summary>The file a server start has been given or is waiting for, or null when none has one. Starts nothing.</summary>
    public async Task<string?> PeekAsync(CancellationToken cancellationToken)
    {
        Task<string>? lookup;
        lock (_lock)
        {
            lookup = _lookup;
        }

        if (lookup is null)
        {
            return null;
        }

        try
        {
            var file = await lookup.WaitAsync(cancellationToken).ConfigureAwait(false);
            return File.Exists(file) ? file : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
