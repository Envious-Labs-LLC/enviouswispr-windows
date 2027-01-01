namespace EnviousWispr.Presentation;

/// <summary>
/// The column widths of the Your Words table: Word, Category and "Fixes when you say", with the Edit button at the end.
/// The heading line and every row ask here, so the same width always puts each column at the same place.
/// </summary>
public static class WordTableColumns
{
    public const double Spacing = 12;

    /// <summary>The line width below which "Fixes when you say" hides and Word and Category share the room.</summary>
    public const double AliasColumnMinWidth = 612;

    /// <summary>How far WinUI moves a list row to the right to make room for its check box.</summary>
    public const double CheckBoxShift = 28;

    private static readonly double[] Shares = [1.4, 1, 1.6];

    /// <summary>The three text columns' widths beside an Edit column <paramref name="actionWidth"/> wide; a hidden one is 0.</summary>
    public static double[] TextWidths(double lineWidth, double actionWidth)
    {
        var shown = lineWidth >= AliasColumnMinWidth ? Shares.Length : Shares.Length - 1;
        var free = Math.Max(0, lineWidth - actionWidth - (Spacing * shown));
        var total = Shares.Take(shown).Sum();
        return [.. Shares.Select((share, index) => index < shown ? free * share / total : 0)];
    }
}
