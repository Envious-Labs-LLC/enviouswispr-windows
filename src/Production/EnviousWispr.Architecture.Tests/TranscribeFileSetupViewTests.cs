namespace EnviousWispr.Architecture.Tests;

/// <summary>The Set up step of Transcribe a File (#924) shows what it is told and reports what was pressed.</summary>
public sealed class TranscribeFileSetupViewTests
{
    [Fact]
    public void TheViewDrawsNoFooterButtonAndReadsNoSettings()
    {
        var folder = Path.Combine(RepositoryRoot(), "src", "Production", "EnviousWispr.App", "Pages", "TranscribeFile");
        var markup = File.ReadAllText(Path.Combine(folder, "TranscribeFileSetupView.xaml"));
        var code = File.ReadAllText(Path.Combine(folder, "TranscribeFileSetupView.xaml.cs"))
            + File.ReadAllText(Path.Combine(folder, "TranscribeFileChoicePages.xaml.cs"));

        // The large button and Back are the page's: the only primary button here is a choice's own Use.
        Assert.DoesNotContain("BrandPrimaryButtonStyle", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("PressPrimary", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("'Back'", markup, StringComparison.Ordinal);
        foreach (var reach in new[] { "MainWindow", "AppSettings", "SettingsStore", "_settings", ".Preferences", "Application.Current as " })
        {
            Assert.DoesNotContain(reach, code, StringComparison.Ordinal);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
