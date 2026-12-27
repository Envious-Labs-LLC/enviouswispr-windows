namespace EnviousWispr.Core.Presentation;

/// <summary>The working pill that a passing note covers, shown again when the note ends. Ref: #699.</summary>
/// <remarks>
/// ANY OTHER STATUS FORGETS IT, so a take that finished or failed under the note keeps its real end. Only a
/// working pill is kept: it is the one that says nothing again by itself.
/// </remarks>
public sealed class PillUnderPassingNote
{
    // Hidden means nothing is covered.
    private DictationStatus _covered = DictationStatus.Quiet(string.Empty);
    private bool _drawingTheNote;

    /// <param name="shown">What the pill says now. A second note leaves what the first one covered.</param>
    /// <param name="showNote">Draws the note.</param>
    public void Cover(DictationStatus? shown, Action showNote)
    {
        ArgumentNullException.ThrowIfNull(showNote);
        if (shown is { State: DictationOverlayState.Processing or DictationOverlayState.Recovering } working)
        {
            _covered = working;
        }

        _drawingTheNote = true;
        try
        {
            showNote();
        }
        finally
        {
            _drawingTheNote = false;
        }
    }

    /// <summary>Whether a working pill is under a note, so the pill is still that take's.</summary>
    public bool IsCovering => _covered.State != DictationOverlayState.Hidden;

    /// <summary>Something else is going on the pill, or nothing is.</summary>
    public void Forget()
    {
        if (!_drawingTheNote)
        {
            _covered = DictationStatus.Quiet(string.Empty);
        }
    }

    /// <summary>What to show as the note ends, once.</summary>
    public DictationStatus? Take()
    {
        var covered = _covered;
        Forget();
        return covered.State == DictationOverlayState.Hidden ? null : covered;
    }
}
