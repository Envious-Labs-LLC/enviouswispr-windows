using System.Xml.Linq;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A language label reads "native name (English name)". A text block takes its direction from the first letter,
/// so where the native name is written right to left the label was laid out backwards: "(Arabic) العربية".
/// Every place that starts a label with such a name has to read in the screen's direction instead. Ref: #38.
/// </summary>
public sealed class LanguageNameDirectionTests
{
    private static readonly XNamespace PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData("Setup, language list row", "Pages/OnboardingPageView.xaml", "Text", "{Binding DisplayTitle}")]
    [InlineData("Language picker row", "LanguagePickerDialog.xaml", "Text", "{Binding DisplayTitle}")]
    [InlineData("Settings, Spoken language box", "Pages/Settings/DictationEngineSectionView.xaml", "x:Name", "WhisperLanguageValueText")]
    [InlineData("Settings, saved but unsupported language notice", "Pages/Settings/DictationEngineSectionView.xaml", "x:Name", "ParakeetLanguageUnsupportedText")]
    public void ALabelThatStartsWithALanguageNameReadsInTheScreensDirection(
        string place, string file, string attribute, string value)
    {
        var name = attribute == "x:Name" ? XamlNs + "Name" : XName.Get(attribute);
        var label = Load(file).Descendants(PresentationNs + "TextBlock")
            .SingleOrDefault(element => (string?)element.Attribute(name) == value);

        Assert.True(label is not null, $"{place}: the label is not in {file} any more. Move this check with it.");
        Assert.True(ReadsInTheScreensDirection(label!), Fault(place));
    }

    [Theory]
    [InlineData("Keybinds, translation language list", "Pages/Settings/KeybindsSectionView.xaml", "RecordTranslateLanguageComboBox")]
    [InlineData("EnviousMeet, transcript language list", "Pages/MeetingTranscriptionView.xaml", "MeetingTranscriptLanguageComboBox")]
    [InlineData("EnviousMeet, live words language list", "Pages/MeetingTranscriptionView.xaml", "MeetingLiveWordsLanguageComboBox")]
    public void ALanguageListDrawsItsNamesInTheScreensDirection(string place, string file, string comboName)
    {
        var combo = Load(file).Descendants(PresentationNs + "ComboBox")
            .SingleOrDefault(element => (string?)element.Attribute(XamlNs + "Name") == comboName);
        Assert.True(combo is not null, $"{place}: {comboName} is not in {file} any more. Move this check with it.");

        var key = ResourceKey((string?)combo!.Attribute("ItemTemplate"));
        Assert.True(key is not null, Fault(place));

        var labels = Load("Theme/Controls.xaml").Descendants(PresentationNs + "DataTemplate")
            .Single(element => (string?)element.Attribute(XamlNs + "Key") == key)
            .Descendants(PresentationNs + "TextBlock")
            .ToList();
        Assert.NotEmpty(labels);
        Assert.All(labels, label => Assert.True(ReadsInTheScreensDirection(label), Fault(place)));
    }

    private static string Fault(string place) =>
        $"{place}: a language written right to left is drawn backwards here, as \"(Arabic) العربية\". "
            + "Give the label BrandLanguageNameStyle, or TextReadingOrder=\"UseFlowDirection\".";

    // Set on the element itself, or by the shared style it names.
    private static bool ReadsInTheScreensDirection(XElement label)
    {
        var own = (string?)label.Attribute("TextReadingOrder");
        if (own is not null)
        {
            return own == "UseFlowDirection";
        }

        var key = ResourceKey((string?)label.Attribute("Style"));
        return key is not null && Load("Theme/Typography.xaml").Descendants(PresentationNs + "Style")
            .Where(style => (string?)style.Attribute(XamlNs + "Key") == key)
            .Elements(PresentationNs + "Setter")
            .Any(setter => (string?)setter.Attribute("Property") == "TextReadingOrder"
                && (string?)setter.Attribute("Value") == "UseFlowDirection");
    }

    private static string? ResourceKey(string? value) =>
        value is not null && value.StartsWith("{StaticResource ", StringComparison.Ordinal)
            ? value["{StaticResource ".Length..].TrimEnd('}').Trim()
            : null;

    private static XDocument Load(string appRelativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.True(directory is not null, "Could not find the repository root.");
        return XDocument.Load(Path.Combine(AppXamlSources.AppDirectory(directory!.FullName), appRelativePath));
    }
}
