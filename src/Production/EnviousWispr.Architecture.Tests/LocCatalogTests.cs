using EnviousWispr.Core.Localization;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a person reads when the app speaks German, French or Spanish, and when a table is wrong (#834).</summary>
/// <remarks>Every test builds its own catalog: <c>Loc.Use</c> would change the language under other tests.</remarks>
public sealed class LocCatalogTests
{
    private const string Table = """
        [
          {"en": "Save", "de": "Sichern", "es": "Guardar", "fr": "Enregistrer"},
          {"en": "Save", "context": "a discount", "de": "Ersparnis", "es": "Ahorro", "fr": "Économie"},
          {"en": "Clear", "de": "", "es": "Borrar", "fr": "Effacer"},
          {"en": "{0} files", "de": "{0} Dateien", "es": "{0} archivos", "fr": "{0} fichiers"},
          {"en": "{0} file", "de": "{0} Datei", "es": "{0} archivo", "fr": "{0} fichier"},
          {"en": "Sent to {0}", "de": "An {1} gesendet", "es": "Enviado a {0}", "fr": "Envoyé à {0}"}
        ]
        """;

    private static LocCatalog In(string language) => LocCatalog.Parse(language, [Table]);

    [Theory]
    [InlineData("de", "Sichern", "Ersparnis")]
    [InlineData("es", "Guardar", "Ahorro")]
    [InlineData("fr", "Enregistrer", "Économie")]
    public void ASentenceIsAnsweredInTheLanguageAndContextSeparatesOneWordsTwoUses(
        string language, string plain, string inContext)
    {
        Assert.Equal(plain, In(language).T("Save"));
        Assert.Equal(inContext, In(language).T("Save", "a discount"));
    }

    [Theory]
    [InlineData("Not in the table")]
    [InlineData("Clear")]
    public void ASentenceWithoutATranslationIsShownInEnglishNeverEmpty(string english) =>
        Assert.Equal(english, In("de").T(english));

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"en": "Save", "de": "Sichern"}""")]
    [InlineData("""["Save"]""")]
    [InlineData("""[{"en": "Save", "de": 5}]""")]
    [InlineData("""[{"en": "Save", "de": "Sichern"}""")]
    public void AWrongOrDamagedTableShowsEnglishSentences(string damaged)
    {
        var catalog = LocCatalog.Parse("de", [Table, damaged]);

        Assert.Equal("en", catalog.Language);
        Assert.Equal("Save", catalog.T("Save"));
        Assert.Equal("2 files", catalog.Plural(2, "{0} file", "{0} files"));
    }

    [Fact]
    public void ATranslationWhosePlaceholdersDoNotFitFallsBackToTheEnglishSentence() =>
        Assert.Equal("Sent to Ada", In("de").Format("Sent to {0}", "Ada"));

    [Fact]
    public void ABrokenFrenchSingularForZeroFallsBackToTheEnglishPlural()
    {
        var broken = LocCatalog.Parse("fr", ["""[{"en": "{0} file", "fr": "{0} fichier }"}]"""]);

        Assert.Equal("0 files", broken.Plural(0, "{0} file", "{0} files"));
    }

    [Theory]
    [InlineData("de", 0, "0 Dateien")]
    [InlineData("de", 1, "1 Datei")]
    [InlineData("fr", 0, "0 fichier")]
    [InlineData("fr", 1, "1 fichier")]
    [InlineData("fr", 2, "2 fichiers")]
    [InlineData("en", 0, "0 files")]
    [InlineData("en", 1, "1 file")]
    public void ACountTakesTheSingularOrPluralOfItsLanguage(string language, long count, string expected) =>
        Assert.Equal(expected, In(language).Plural(count, "{0} file", "{0} files"));

    [Fact]
    public void AFrenchZeroWithNoTranslationKeepsEnglishGrammar() =>
        Assert.Equal("0 notes", In("fr").Plural(0, "{0} note", "{0} notes"));

    [Theory]
    [InlineData("de", "Design")]
    [InlineData("es", "Tema")]
    [InlineData("fr", "Thème")]
    public void TheTablesShippedInTheAppLoad(string language, string theme) =>
        Assert.Equal(theme, LocCatalog.Load(language).T("Theme"));
}
