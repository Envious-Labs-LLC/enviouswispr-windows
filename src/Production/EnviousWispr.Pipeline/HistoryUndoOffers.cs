namespace EnviousWispr.Pipeline;

/// <summary>
/// The Undo offers on screen. Each holds the only copy of an entry's old words, so an Undo that could not be saved
/// keeps its offer. Used from the window's thread only. Ref: #522.
/// </summary>
public sealed class HistoryUndoOffers
{
    private readonly Dictionary<Guid, HistoryRetranscriptionUndo> _offers = [];
    private readonly HashSet<Guid> _running = [];
    private int _visit;

    public bool Has(Guid entryId) => _offers.ContainsKey(entryId);

    public void Offer(Guid entryId, HistoryRetranscriptionUndo undo) => _offers[entryId] = undo;

    public void Forget(Guid entryId) => _offers.Remove(entryId);

    /// <summary>The person left History: no offer survives, including one whose Undo is still running.</summary>
    public void ForgetAll()
    {
        _offers.Clear();
        _visit++;
    }

    /// <returns>What became of the Undo; null when there was none to run or one is already running.</returns>
    public async Task<HistoryRetranscriptionStatus?> UndoAsync(
        Guid entryId,
        Func<HistoryRetranscriptionUndo, Task<HistoryRetranscriptionStatus>> putBack)
    {
        ArgumentNullException.ThrowIfNull(putBack);
        if (_running.Contains(entryId) || !_offers.Remove(entryId, out var undo))
        {
            return null;
        }

        _running.Add(entryId);
        var visit = _visit;
        var status = HistoryRetranscriptionStatus.Failed;
        try
        {
            status = await putBack(undo).ConfigureAwait(true);
        }
        finally
        {
            _running.Remove(entryId);
            if (status is HistoryRetranscriptionStatus.Failed or HistoryRetranscriptionStatus.Refused && visit == _visit)
            {
                // A newer run's offer on the same entry stands.
                _offers.TryAdd(entryId, undo);
            }
        }

        return status;
    }
}
