using EnviousWispr.Core.Localization;

namespace EnviousWispr.Architecture.Tests;

/// <summary>How a download or memory size reads on a German, Spanish or French screen (#834).</summary>
public sealed class SizeTextTests
{
    [Theory]
    [InlineData("1.4 GB", "de", "1,4 GB")]
    [InlineData("1.4 GB", "es", "1,4 GB")]
    [InlineData("1.4 GB", "fr", "1,4 Go")]
    [InlineData("1.4 GB", "en", "1.4 GB")]
    [InlineData("638 MB", "fr", "638 Mo")]
    [InlineData("~1.6 GB memory", "fr", "~1,6 Go memory")]
    public void ASizeIsWrittenTheWayTheLanguageWritesIt(string label, string language, string shown) =>
        Assert.Equal(shown, SizeText.Shown(label, language));
}
