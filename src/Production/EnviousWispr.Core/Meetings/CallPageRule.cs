using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Meetings;

public enum CallPageRole
{
    Other,
    Text,
    MenuItem,
}

/// <summary>One element of a call page, as a reader sees it.</summary>
public sealed record CallPageNode(string ClassName, string Text, CallPageRole Role, IReadOnlyList<CallPageNode> Children);

/// <summary>One person's tile on a call page. <see cref="Name"/> is null when the tile shows none that can be read.</summary>
public sealed record CallTile(string? Name, bool Talking);

/// <summary>
/// How one call app's page shows its people: which elements are their tiles, whose name a tile shows and whether it
/// shows that person talking. The rules are the Mac app's rule table for the same call apps (revision 4). When a
/// call app changes its page, nothing is read and the speakers keep their numbers.
/// </summary>
public sealed partial class CallPageRule
{
    /// <summary>Longer than this is not taken for a person's name; it is what the name box holds.</summary>
    public const int MaximumNameLength = 60;

    /// <summary>How long after somebody speaks a call page shows it.</summary>
    public static readonly TimeSpan TalkingLag = TimeSpan.FromMilliseconds(500);

    private readonly Func<Uri, bool> _isCallAddress;
    private readonly Func<CallPageNode, bool> _isTile;
    private readonly bool _nameIsOwnLabel;
    private readonly string _nameSuffix;
    private readonly string[] _talkingClasses;

    private CallPageRule(
        string windowTitle,
        Func<Uri, bool> isCallAddress,
        Func<CallPageNode, bool> isTile,
        bool nameIsOwnLabel,
        string nameSuffix,
        string[] talkingClasses,
        string? joinedCallButtonId = null,
        bool hasCallClock = false)
    {
        WindowTitle = windowTitle;
        _isCallAddress = isCallAddress;
        _isTile = isTile;
        _nameIsOwnLabel = nameIsOwnLabel;
        _nameSuffix = nameSuffix;
        _talkingClasses = talkingClasses;
        JoinedCallButtonId = joinedCallButtonId;
        HasCallClock = hasCallClock;
    }

    /// <summary>
    /// The id of a button the page has only while in a call, for a call app whose address does not say whether there
    /// is one. Without that button the page is not a call page and nothing else of it is read.
    /// </summary>
    public string? JoinedCallButtonId { get; }

    /// <summary>
    /// Whether the call page shows a clock that counts the seconds of the call. A page the browser has stopped
    /// drawing goes on answering with what it last showed, that clock included, so a look at such a page is kept
    /// only once its clock has moved on. Google Meet's page has none: it needs another proof before it is released.
    /// </summary>
    public bool HasCallClock { get; }

    /// <summary>Google Meet: the tile is known by a class, and shows its name as text inside it.</summary>
    public static CallPageRule Meet { get; } = new(
        "Meet",
        address => IsHost(address, "meet.google.com") && MeetCallPath().IsMatch(address.AbsolutePath),
        node => HasClass(node.ClassName, "oZRSLe"),
        nameIsOwnLabel: false,
        nameSuffix: string.Empty,
        ["kssMZb", "BlxGDf"]);

    /// <summary>
    /// Microsoft Teams in a browser: a tile is a menu item whose own label is the name. Its address is the same
    /// with or without a call, so the page must also show the button that leaves a joined call.
    /// </summary>
    public static CallPageRule TeamsWeb { get; } = new(
        "Teams",
        address => IsHost(address, "teams.live.com") || IsHost(address, "teams.microsoft.com") ||
            IsHost(address, "teams.cloud.microsoft") || IsHost(address, "gov.teams.microsoft.us"),
        node => node.Role == CallPageRole.MenuItem,
        nameIsOwnLabel: true,
        nameSuffix: " Unverified",
        ["vdi-frame-occlusion"],
        // The button the app already knows a joined Teams call by, the same in every language.
        joinedCallButtonId: "hangup-button",
        hasCallClock: true);

    /// <summary>In the order they are preferred: an address that names a call before one that does not.</summary>
    public static IReadOnlyList<CallPageRule> All { get; } = [Meet, TeamsWeb];

    /// <summary>
    /// The rules the app reads with, in the same order: the switch for each call service. Google Meet's stays out until
    /// it has passed a real call of its own. Ref: #837.
    /// </summary>
    public static IReadOnlyList<CallPageRule> Released { get; } = [TeamsWeb];

    /// <summary>What a browser window's title holds while it shows this call app.</summary>
    public string WindowTitle { get; }

    /// <summary>The seconds a clock such as 02:14 or 1:02:03 stands for, or null when the text is not one.</summary>
    public static int? ClockSeconds(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var match = Clock().Match(text.Trim());
        if (!match.Success)
        {
            return null;
        }

        var hours = match.Groups[1].Success ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : 0;
        return (hours * 3600) +
            (int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) * 60) +
            int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
    }

    // Teams writes a word of its own after the name of a guest it has not checked, in the language it is shown in. Each
    // language here was seen on a real call: what its leave button said, and the word on the other guests' tiles.
    private static readonly (string Leave, string NameSuffix)[] TeamsLanguages =
    [
        ("Leave", " Unverified"),
        ("Verlassen", " Ungeprüft"),
        ("Quitter", " Non vérifié"),
        ("Salir", " No comprobado"),
    ];

    /// <summary>
    /// The word to cut from a guest's name on a Teams page, known by what its leave button says; null for a language
    /// not seen yet. Such a page is not read and its speakers keep their numbers, because a name could keep that word.
    /// </summary>
    public static string? TeamsNameSuffix(string leaveLabel)
    {
        ArgumentNullException.ThrowIfNull(leaveLabel);
        var said = Plain(leaveLabel).Trim();
        foreach (var (leave, suffix) in TeamsLanguages)
        {
            // A keyboard shortcut may follow, in brackets.
            if (said == leave || said.StartsWith(leave + " (", StringComparison.Ordinal))
            {
                return suffix;
            }
        }

        return null;
    }

    /// <summary>The first clock written under an element, in page order; null when there is none.</summary>
    public static int? FirstClock(CallPageNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return root.Role == CallPageRole.Text && ClockSeconds(root.Text) is { } seconds
            ? seconds
            : root.Children.Select(FirstClock).FirstOrDefault(found => found is not null);
    }

    public bool IsCallAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && _isCallAddress(uri);

    public bool IsTile(CallPageNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return _isTile(node);
    }

    /// <summary>
    /// The people tiles under an element. <paramref name="nameSuffix"/> is the word the page writes after a name,
    /// where the page's language says which; the rule's own when none is given.
    /// </summary>
    public IReadOnlyList<CallTile> ReadTiles(CallPageNode root, string? nameSuffix = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        var tiles = new List<CallTile>();
        Visit(root);
        return tiles;

        void Visit(CallPageNode node)
        {
            if (_isTile(node))
            {
                var suffix = nameSuffix ?? _nameSuffix;
                tiles.Add(new CallTile(_nameIsOwnLabel ? Name(node.Text, suffix) : NameIn(node, suffix), IsTalking(node)));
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

    private static string? Name(string label, string suffix)
    {
        var name = OneForm(label.Trim());
        if (suffix.Length > 0)
        {
            var plain = Plain(name);
            if (plain.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length].TrimEnd();
            }
            else if (TeamsLanguages.Any(language => plain.EndsWith(language.NameSuffix, StringComparison.Ordinal)))
            {
                // The page's leave button speaks one language and this tile another: the word cannot be told apart
                // from the name with confidence, so nobody is named from it.
                return null;
            }
        }

        return name.Length is > 0 and <= MaximumNameLength ? name : null;
    }

    // The first text in the tile's own part of the page; a tile inside it speaks for itself.
    private string? NameIn(CallPageNode tile, string suffix)
    {
        foreach (var child in tile.Children)
        {
            if (_isTile(child))
            {
                continue;
            }

            if (child.Role == CallPageRole.Text && !string.IsNullOrWhiteSpace(child.Text))
            {
                return Name(child.Text, suffix);
            }

            if (NameIn(child, suffix) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private bool IsTalking(CallPageNode node) =>
        _talkingClasses.Any(talking => HasClass(node.ClassName, talking)) ||
        node.Children.Any(child => !_isTile(child) && IsTalking(child));

    // An accented letter written as one character or as a letter and its accent is the same word.
    private static string OneForm(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Half of a character pair, which no form can be made of: the text stays as it is.
            return text;
        }
    }

    // The same text for comparing: one form, and a no-break blank read as a blank. As long as the one-form text.
    private static string Plain(string text) => OneForm(text).Replace('\u00A0', ' ').Replace('\u202F', ' ');

    private static bool IsHost(Uri address, string host) => string.Equals(address.Host, host, StringComparison.OrdinalIgnoreCase);

    private static bool HasClass(string classNames, string wanted) =>
        classNames.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(wanted, StringComparer.Ordinal);

    [GeneratedRegex("^/(meet/)?[a-z]{3}-[a-z]{4}-[a-z]{3}/?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex MeetCallPath();

    [GeneratedRegex("^(?:([0-9]{1,2}):)?([0-9]{1,3}):([0-5][0-9])$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Clock();
}
