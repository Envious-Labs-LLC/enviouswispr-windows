using System.Text.Json;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Spoken language names in the app's language (#834). Every test uses its own catalog, never the global.</summary>
public sealed class LanguageScreenNamesTests
{
    private static readonly string[] Listed = LanguageCatalog.PickerEntries
        .Select(entry => entry.EnglishName)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [Theory]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    public void EveryListedLanguageHasANameAndNoNameIsLeftOver(string language)
    {
        var table = LocCatalog.EmbeddedTables().Single(table => table.Name == "languagenames.json");
        using var document = JsonDocument.Parse(table.Json);
        var named = document.RootElement.EnumerateArray()
            .Where(row => row.GetProperty("context").GetString() == LanguageScreenNames.Context &&
                !string.IsNullOrWhiteSpace(row.GetProperty(language).GetString()))
            .Select(row => row.GetProperty("en").GetString()!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // A language added to the list without its name fails here, by name.
        Assert.Equal(Listed, named);
    }

    [Theory]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    public void EveryLanguageIsFoundByItsEnglishNameAndByTheShownName(string language)
    {
        var catalog = LocCatalog.Load(language);

        foreach (var entry in LanguageCatalog.PickerEntries)
        {
            Assert.True(LanguageScreenNames.Matches(entry, entry.EnglishName, catalog), entry.EnglishName);
            Assert.True(LanguageScreenNames.Matches(entry, LanguageScreenNames.InList(entry, catalog), catalog), entry.EnglishName);
            Assert.True(LanguageScreenNames.IsNamed(entry, entry.EnglishName, catalog), entry.EnglishName);
        }
    }

    [Theory]
    [InlineData("de", "es", "Español (Spanisch)", "Spanisch")]
    [InlineData("es", "de", "Deutsch (Alemán)", "alemán")]
    [InlineData("fr", "de", "Deutsch (Allemand)", "allemand")]
    [InlineData("de", "de", "Deutsch", "Deutsch")]
    [InlineData("fr", "fr", "Français", "français")]
    [InlineData("es", "es", "Español", "español")]
    public void ARowShowsBothNamesAndASentenceShowsOne(string app, string spoken, string inList, string inSentence)
    {
        var catalog = LocCatalog.Load(app);
        Assert.True(LanguageCatalog.TryGetEntry(spoken, out var entry));

        Assert.Equal(inList, LanguageScreenNames.InList(entry, catalog));
        Assert.Equal(inSentence, LanguageScreenNames.InSentence(spoken, entry.EnglishName, catalog));
    }

    [Fact]
    public void EnglishShowsWhatItShowedBefore()
    {
        var english = LocCatalog.English;

        foreach (var entry in LanguageCatalog.PickerEntries)
        {
            Assert.Equal(entry.DisplayName, LanguageScreenNames.InList(entry, english));
            Assert.Equal("as before", LanguageScreenNames.InSentence(entry.Code, "as before", english));
        }

        // The saved choice on the settings page, unknown and automatic codes and both spellings included.
        foreach (var code in LanguageCatalog.PickerEntries.Select(entry => entry.Code).Append(LanguageCatalog.AutomaticCode).Append("zz"))
        {
            foreach (var spelling in Enum.GetValues<EnglishSpelling>())
            {
                Assert.Equal(LanguageCatalog.DisplayNameFor(code, spelling), LanguageScreenNames.ForChoice(code, spelling));
            }
        }

        Assert.Same(LanguageCatalog.PickerEntries, LanguageScreenNames.InScreenOrder(LanguageCatalog.PickerEntries, english));
        Assert.Equal(TranslationTargetCatalog.All, TranslationTargetCatalog.InScreenOrder(english));
    }

    [Fact]
    public void TheListIsOrderedByTheShownNameAndBritishEnglishStaysAfterEnglish()
    {
        var spanish = LocCatalog.Load("es");

        var codes = LanguageScreenNames.InScreenOrder(LanguageCatalog.PickerEntries, spanish)
            .Select(entry => entry.Code)
            .ToList();

        Assert.Equal(LanguageCatalog.PickerEntries.Count, codes.Count);
        Assert.Equal(codes.IndexOf("en") + 1, codes.IndexOf(LanguageCatalog.EnglishUkCode));
        // By "Deutsch (Alemán)" and "Español", not by German and Spanish.
        Assert.True(codes.IndexOf("de") < codes.IndexOf("es"));
        var targets = TranslationTargetCatalog.InScreenOrder(spanish).Select(target => target.Code).ToList();
        Assert.Equal(TranslationTargetCatalog.All.Count, targets.Count);
        Assert.True(targets.IndexOf("de") < targets.IndexOf("es"));
    }

    [Fact]
    public void OutsideEnglishAnAccentLeftOffStillFindsTheLanguage()
    {
        Assert.True(LanguageCatalog.TryGetEntry("de", out var german));

        Assert.True(LanguageScreenNames.Matches(german, "aleman", LocCatalog.Load("es")));
        Assert.True(LanguageScreenNames.IsNamed(german, "aleman", LocCatalog.Load("es")));
        Assert.False(LanguageScreenNames.Matches(german, "aleman", LocCatalog.Load("de")));
        // The row above the list, too. English keeps its own test of the English title.
        Assert.True(LanguageScreenNames.MatchesAutomatic("detection automatique", LocCatalog.Load("fr")));
        Assert.False(LanguageScreenNames.MatchesAutomatic("detection", LocCatalog.English));
    }
}
