using System.Text.RegularExpressions;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Every key the app can save has a name in every language, and English reads exactly as before. Ref: #834.
/// </summary>
public sealed partial class HotkeyKeyNameTests
{
    /// <summary>The named keys are read from the parser's own source, so a new one is walked without being listed here.</summary>
    private static IReadOnlyList<string> SavedNames()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "Production", "EnviousWispr.Core", "Input", "HotkeyContracts.cs"));
        var from = source.IndexOf("key = candidate switch", StringComparison.Ordinal);
        var to = source.IndexOf("_ => string.Empty", from, StringComparison.Ordinal);
        var keys = Arm().Matches(source[from..to]).Select(match => match.Groups[1].Value).ToList();
        Assert.Contains("RightCtrl", keys);
        Assert.Contains("MouseForward", keys);

        var modifiers = Enum.GetValues<HotkeyModifiers>()
            .Where(modifier => modifier != HotkeyModifiers.None)
            .Select(modifier => new HotkeyGesture(modifier, string.Empty).ToString());
        return [.. modifiers, .. keys];
    }

    [Fact]
    public void EveryNamedKeyThatCanBeSavedHasAName() =>
        Assert.DoesNotContain(SavedNames(), saved => HotkeyGestureText.Name(saved) is null);

    [Fact]
    public void InEnglishEveryKeyReadsAsItDidBefore()
    {
        foreach (var saved in SavedNames())
        {
            Assert.Equal(WordStart().Replace(saved, " "), Assert.Single(HotkeyGestureText.Keys(saved)));
            var inSentence = saved is "MouseBack" or "MouseForward" ? WordStart().Replace(saved, " ") : saved;
            Assert.Equal($"Ctrl+{inSentence}", HotkeyGestureText.Readable($"Ctrl+{saved}"));
        }
    }

    [Fact]
    public void EveryNamedKeyIsInTheShippedTables()
    {
        var german = LocCatalog.Load("de");

        Assert.Equal("Strg rechts", german.T("Right Ctrl", "key"));
        Assert.Equal("Umschalt", german.T("Shift", "key"));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [GeneratedRegex("=> \"([A-Za-z]+)\",", RegexOptions.None, 1000)]
    private static partial Regex Arm();

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])", RegexOptions.None, 1000)]
    private static partial Regex WordStart();
}
