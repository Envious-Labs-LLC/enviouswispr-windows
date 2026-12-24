using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Pipeline;

/// <summary>The engine one file run uses: dictation's own, borrowed, or a second one that lives only as long as the run. Ref: #522.</summary>
/// <remarks>
/// A BORROWED ENGINE IS NEVER DISPOSED, AND A ONE-TIME ENGINE ALWAYS IS. Disposing the run's lease is the only way the
/// second model leaves memory, so the caller holds it in an <c>await using</c> and every way out of the run frees it.
/// </remarks>
public sealed class FileRunEngine : IAsyncDisposable
{
    private readonly Func<ITranscriptionEngine?> _engine;
    private readonly IAsyncDisposable? _owned;

    private readonly Action<Exception>? _closeFailed;

    private FileRunEngine(Func<ITranscriptionEngine?> engine, IAsyncDisposable? owned, Action<Exception>? closeFailed = null)
    {
        _engine = engine;
        _owned = owned;
        _closeFailed = closeFailed;
    }

    /// <summary>Read again for every piece, as dictation's engine is read today.</summary>
    public ITranscriptionEngine? Current => _engine();

    /// <summary>Whether this run started a second engine of its own.</summary>
    public bool IsOneTime => _owned is not null;

    /// <param name="chosen">The model asked for this run; null means the one dictation uses.</param>
    /// <param name="borrowable">The model dictation's engine holds, or null when a run must not borrow it.</param>
    /// <param name="everyday">Dictation's engine, null while there is none.</param>
    /// <param name="startOneTime">Starts an engine for one model; null when it cannot be loaded.</param>
    /// <param name="closeFailed">Told when the second engine does not close cleanly.</param>
    /// <returns>Null when there is no engine to run with.</returns>
    public static async Task<FileRunEngine?> AcquireAsync<TEngine>(
        FinalAsrEngine? chosen,
        FinalAsrEngine? borrowable,
        Func<ITranscriptionEngine?> everyday,
        Func<FinalAsrEngine, CancellationToken, Task<TEngine?>> startOneTime,
        CancellationToken cancellationToken,
        Action<Exception>? closeFailed = null)
        where TEngine : class, ITranscriptionEngine, IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(everyday);
        ArgumentNullException.ThrowIfNull(startOneTime);
        if (chosen is not { } model || model == borrowable)
        {
            return everyday() is null ? null : new FileRunEngine(everyday, owned: null);
        }

        var started = await startOneTime(model, cancellationToken).ConfigureAwait(false);
        return started is null ? null : new FileRunEngine(() => started, started, closeFailed);
    }

    /// <summary>
    /// Never throws: by now the run has its words, and an engine that fails to close must not take them away.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_owned is null)
        {
            return;
        }

        try
        {
            await _owned.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _closeFailed?.Invoke(exception);
        }
    }
}
