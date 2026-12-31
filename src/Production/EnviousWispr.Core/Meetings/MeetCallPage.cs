using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Meetings;

/// <summary>One element of a call page, as a reader sees it.</summary>
public sealed record CallPageNode(string ClassName, string Text, bool IsText, IReadOnlyList<CallPageNode> Children);

/// <summary>One person's tile on a call page. <see cref="Name"/> is null when the tile shows none that can be read.</summary>
public sealed record CallTile(string? Name, bool Talking);

/// <summary>
/// Google Meet's call page: which elements are people's tiles, whose name a tile shows and whether it shows that
/// person talking. The class names are the ones the Mac app's rule table carries for Meet (revision 4). When Meet
/// renames one, nothing is read and the speakers keep their numbers.
/// </summary>
public static partial class MeetCallPage
{
    public const string TileClass = "oZRSLe";

    /// <summary>How long after somebody speaks the page shows it.</summary>
    public static readonly TimeSpan TalkingLag = TimeSpan.FromMilliseconds(500);

    /// <summary>Longer than this is not taken for a person's name; it is what the name box holds.</summary>
    public const int MaximumNameLength = 60;

    private static readonly string[] TalkingClasses = ["kssMZb", "BlxGDf"];

    public static bool IsCallAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "meet.google.com", StringComparison.OrdinalIgnoreCase) &&
        CallPath().IsMatch(uri.AbsolutePath);

    public static bool IsTile(CallPageNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return HasClass(node.ClassName, TileClass);
    }

    public static IReadOnlyList<CallTile> ReadTiles(CallPageNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var tiles = new List<CallTile>();
        Visit(root);
        return tiles;

        void Visit(CallPageNode node)
        {
            if (IsTile(node))
            {
                tiles.Add(new CallTile(NameIn(node), IsTalking(node)));
            }

            foreach (var child in node.Children)
            {
                Visit(child);
            }
        }
    }

    /// <summary>
    /// Who the tiles show talking, or null when the reading cannot be trusted: there is no tile, or somebody
    /// talking has no name or a name another tile carries too. An empty list is a good reading of silence.
    /// </summary>
    public static IReadOnlyList<string>? TalkingNames(IReadOnlyList<CallTile> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        if (tiles.Count == 0)
        {
            return null;
        }

        var talking = new List<string>();
        foreach (var tile in tiles)
        {
            if (!tile.Talking)
            {
                continue;
            }

            if (tile.Name is null || tiles.Count(other => string.Equals(other.Name, tile.Name, StringComparison.Ordinal)) > 1)
            {
                return null;
            }

            talking.Add(tile.Name);
        }

        return talking;
    }

    // The first text in the tile's own part of the page; a tile inside it speaks for itself.
    private static string? NameIn(CallPageNode tile)
    {
        foreach (var child in tile.Children)
        {
            if (IsTile(child))
            {
                continue;
            }

            if (child.IsText && !string.IsNullOrWhiteSpace(child.Text))
            {
                var name = child.Text.Trim();
                return name.Length <= MaximumNameLength ? name : null;
            }

            if (NameIn(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private static bool IsTalking(CallPageNode node)
    {
        foreach (var talking in TalkingClasses)
        {
            if (HasClass(node.ClassName, talking))
            {
                return true;
            }
        }

        return node.Children.Any(child => !IsTile(child) && IsTalking(child));
    }

    private static bool HasClass(string classNames, string wanted) =>
        classNames.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(wanted, StringComparer.Ordinal);

    [GeneratedRegex("^/(meet/)?[a-z]{3}-[a-z]{4}-[a-z]{3}/?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex CallPath();
}
