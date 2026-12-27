namespace EnviousWispr.Core.Presentation;

/// <summary>The learned card a working pill turned away, offered again when the pill is free. Ref: #714.</summary>
/// <remarks>
/// IT WAITS ONLY A SHORT TIME, so its Undo is never offered long after the edit it is about. A newer card
/// replaces it. Called on the pill's own thread.
/// </remarks>
public sealed class LearnedCardWaiting
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private Card? _waiting;

    /// <param name="cardId">The card's own id, for <see cref="Withdraw"/>.</param>
    /// <param name="show">Puts the card on the pill; false while the pill is busy with a take.</param>
    /// <param name="shown">The card reached the screen.</param>
    /// <param name="dropped">The card will never be shown.</param>
    /// <param name="now">Milliseconds on a clock that only goes forward.</param>
    public void Offer(Guid cardId, Func<bool> show, Action shown, Action dropped, long now)
    {
        ArgumentNullException.ThrowIfNull(show);
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(dropped);
        var replaced = _waiting;
        _waiting = null;
        replaced?.Dropped();

        if (show())
        {
            shown();
            return;
        }

        _waiting = new Card(cardId, show, shown, dropped, now + (long)Patience.TotalMilliseconds);
    }

    public void PillIsFree(long now)
    {
        if (_waiting is not { } card)
        {
            return;
        }

        if (now > card.Until)
        {
            _waiting = null;
            card.Dropped();
            return;
        }

        if (card.Show())
        {
            _waiting = null;
            card.Shown();
        }
    }

    /// <summary>The card's word is no longer offered, so a waiting card is forgotten.</summary>
    public void Withdraw(Guid cardId)
    {
        if (_waiting?.Id == cardId)
        {
            _waiting = null;
        }
    }

    private sealed record Card(Guid Id, Func<bool> Show, Action Shown, Action Dropped, long Until);
}
