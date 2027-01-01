using System.Globalization;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Which language the app starts in, and the one-word file that keeps the choice. Ref: #834.</summary>
public sealed class InterfaceLanguagesTests
{
    [Theory]
    [InlineData("fr", "de-DE", "fr")]
    [InlineData("en", "de-DE", "en")]
    [InlineData("system", "de-AT", "de")]
    // The first of the person's languages that ships, not only the first.
    [InlineData("system", "nl-NL,es-MX,de-DE", "es")]
    [InlineData("system", "nl-NL,ja-JP", "en")]
    [InlineData("system", "", "en")]
    public void TheChoiceWinsAndOtherwiseWindowsIsFollowed(string choice, string windows, string expected) =>
        Assert.Equal(expected, InterfaceLanguages.Resolve(choice, windows.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("de", "de-CH,en-US", "de-CH")]
    [InlineData("fr", "de-DE,en-US", "fr-FR")]
    [InlineData("en", "de-DE,en-GB", "en-GB")]
    public void WindowsIsToldThePersonsOwnRegionWhereTheyNamedOne(string language, string windows, string expected) =>
        Assert.Equal(expected, InterfaceLanguages.WindowsTag(language, windows.Split(',')));

    [Fact]
    public void ASavedChoiceIsReadBack()
    {
        using var folder = new TemporaryFolder();

        Assert.True(InterfaceLanguages.TrySaveChoice(folder.Path, "de"));
        Assert.Equal("de", InterfaceLanguages.ReadChoice(folder.Path));
        Assert.True(InterfaceLanguages.TrySaveChoice(folder.Path, InterfaceLanguages.SystemDefault));
        Assert.Equal(InterfaceLanguages.SystemDefault, InterfaceLanguages.ReadChoice(folder.Path));
        Assert.Equal([InterfaceLanguages.FileName], Directory.GetFiles(folder.Path).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("nl")]
    [InlineData("german")]
    [InlineData("")]
    [InlineData("de, but a great deal more than one word")]
    public void WhatIsNotOneOfTheKnownWordsFollowsWindowsAndIsLeftAsItIs(string content)
    {
        using var folder = new TemporaryFolder();
        var file = Path.Combine(folder.Path, InterfaceLanguages.FileName);
        File.WriteAllText(file, content);

        Assert.Equal(InterfaceLanguages.SystemDefault, InterfaceLanguages.ReadChoice(folder.Path));
        Assert.Equal(content, File.ReadAllText(file));
    }

    [Fact]
    public void AChoiceThatCannotBeWrittenIsReported()
    {
        using var folder = new TemporaryFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, InterfaceLanguages.FileName));

        Assert.False(InterfaceLanguages.TrySaveChoice(folder.Path, "de"));
        Assert.Equal(InterfaceLanguages.SystemDefault, InterfaceLanguages.ReadChoice(folder.Path));
    }

    [Fact]
    public void OnlyAKnownWordIsSaved()
    {
        using var folder = new TemporaryFolder();

        Assert.False(InterfaceLanguages.TrySaveChoice(folder.Path, @"..\de"));
        Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
    }

    // The date is the app language's, the clock stays Windows'. The comma of the British long date differs between
    // Windows versions, so it is left out of the comparison.
    [Theory]
    [InlineData("en-US", "de", "Donnerstag 31. Dezember 2026 2:05 PM", "31.12.2026")]
    [InlineData("es-ES", "de", "Donnerstag 31. Dezember 2026 14:05", "31.12.2026")]
    [InlineData("en-US", "fr", "jeudi 31 d\u00E9cembre 2026 2:05 PM", "31/12/2026")]
    [InlineData("de-DE", "es", "jueves 31 de diciembre de 2026 14:05", "31/12/2026")]
    [InlineData("he-IL", "fr", "jeudi 31 d\u00E9cembre 2026 14:05", "31/12/2026")]
    // A region that writes the day first keeps it in an English app.
    [InlineData("de-DE", "en", "Thursday 31 December 2026 14:05", "31/12/2026")]
    [InlineData("nl-NL", "en", "Thursday 31 December 2026 14:05", "31/12/2026")]
    // Its own date carries words ("de"); none of them reaches the English one.
    [InlineData("pt-PT", "en", "Thursday 31 December 2026 14:05", "31/12/2026")]
    // Every other region gets the month first.
    [InlineData("ja-JP", "en", "Thursday December 31 2026 14:05", "12/31/2026")]
    // A Windows set to the app's own language is left as it is.
    [InlineData("de-AT", "de", "Donnerstag 31. Dezember 2026 14:05", "31.12.2026")]
    [InlineData("en-US", "en", "Thursday December 31 2026 2:05 PM", "12/31/2026")]
    public void AScreenDateIsWrittenAsTheAppsLanguageWritesIt(string windows, string language, string longDate, string shortDate)
    {
        var culture = ScreenDates.For(new CultureInfo(windows, useUserOverride: false), language);
        var at = new DateTime(2026, 12, 31, 14, 5, 0);

        Assert.Equal(longDate, at.ToString("f", culture).Replace(",", "", StringComparison.Ordinal));
        Assert.Equal(shortDate, at.ToString("d", culture));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder() => Path = Directory.CreateTempSubdirectory("ew-language-").FullName;

        public string Path { get; }

        public void Dispose()
        {
            var file = System.IO.Path.Combine(Path, InterfaceLanguages.FileName);
            if (Directory.Exists(file))
            {
                Directory.Delete(file);
            }

            foreach (var entry in Directory.GetFiles(Path))
            {
                File.Delete(entry);
            }

            Directory.Delete(Path);
        }
    }
}
