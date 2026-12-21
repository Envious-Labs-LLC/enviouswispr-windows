using System.Xml.Linq;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave3ASettingsLazyIaTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace ControlsNs = "using:EnviousWispr.App.Controls";

    [Fact]
    public void SettingsPageShellDropsRedundantHeaderAndJumpingBannersInFavorOfLazySlots()
    {
        var root = FindRepositoryRoot();
        var shellPath = Path.Combine(AppXamlSources.AppDirectory(root), "Pages", "SettingsPageView.xaml");
        var shellText = File.ReadAllText(shellPath);
        var shellDoc = XDocument.Load(shellPath);

        Assert.DoesNotContain("SettingsPageTitle", shellText, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsPageDescription", shellText, StringComparison.Ordinal);
        Assert.DoesNotContain("FrozenPerRecordingBanner", shellText, StringComparison.Ordinal);
        Assert.DoesNotContain("TranscriptionEngineSection", shellText, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdatesSection", shellText, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivacySection", shellText, StringComparison.Ordinal);

        string[] expectedSlots =
        [
            "DictationEngineSlot",
            "DictationMicrophoneSlot",
            "DictationLivePreviewSlot",
            "DictationPillSlot",
            "DictationChimesSlot",
            "DictationClipboardSlot",
            "KeybindsSlot",
            "TranscribeFileSlot",
            "AiPolishSlot",
            "AppAppearanceSlot",
            "AppPermissionsSlot",
            "AppPrivacySlot",
            "AppRecordingsSlot",
            "AppBackupSlot",
            "AppUpdatesLicensesSlot",
            "DiagnosticsSlot",
        ];
        foreach (var slotName in expectedSlots)
        {
            Assert.NotNull(shellDoc.Descendants().SingleOrDefault(e =>
                (string?)e.Attribute(XamlNs + "Name") == slotName));
        }

        var shellCs = File.ReadAllText(Path.Combine(AppXamlSources.AppDirectory(root), "Pages", "SettingsPageView.xaml.cs"));
        Assert.Contains("FindNamedInLoadedSections", shellCs, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsSectionsWireRowHoverPurpleIconsAndSplitIaCleanly()
    {
        var root = FindRepositoryRoot();
        var fullDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var rowHoverCs = File.ReadAllText(Path.Combine(AppXamlSources.AppDirectory(root), "Controls", "RowHover.cs"));

        Assert.Contains("BrandRowHoverBrush", rowHoverCs, StringComparison.Ordinal);
        Assert.Contains("ThemeResourceLookup.Resolve", rowHoverCs, StringComparison.Ordinal);

        var rowHoverCount = fullDoc.Descendants()
            .Count(el => string.Equals(
                (string?)el.Attribute(ControlsNs + "RowHover.IsEnabled"),
                "True",
                StringComparison.Ordinal));
        Assert.True(rowHoverCount >= 20, $"Expected RowHover on clickable settings rows; found {rowHoverCount}.");

        var appDir = AppXamlSources.AppDirectory(root);
        var appearanceDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "AppAppearanceSectionView.xaml"));
        Assert.DoesNotContain(appearanceDoc.Descendants(), e => (string?)e.Attribute(XamlNs + "Name") == "InstallUpdatesAutomaticallyToggle");

        var updatesDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "AppUpdatesLicensesSectionView.xaml"));
        Assert.NotNull(updatesDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "ViewGplLicenseButton"));
        Assert.NotNull(updatesDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "ViewThirdPartyNoticesButton"));

        var yourDataCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.YourData.cs"));
        Assert.Contains("ShowOpenSourceLicenseDocumentAsync", yourDataCs, StringComparison.Ordinal);
        Assert.Contains("FontSize = 14", yourDataCs, StringComparison.Ordinal);

        var privacyDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "AppPrivacySectionView.xaml"));
        Assert.NotNull(privacyDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "ShareUsageMetricsToggle"));
        Assert.NotNull(privacyDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "SendCrashReportsToggle"));

        var recordingsDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "AppRecordingsSectionView.xaml"));
        Assert.NotNull(recordingsDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "HistorySettingsSection"));

        var keybindsDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "KeybindsSectionView.xaml"));
        Assert.Null(keybindsDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "AutoStopToggle"));

        var engineDoc = XDocument.Load(Path.Combine(appDir, "Pages", "Settings", "DictationEngineSectionView.xaml"));
        Assert.NotNull(engineDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "AutoStopToggle"));
        Assert.Null(engineDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "WordCorrectionToggle"));
    }

    [Fact]
    public void OpenSourceLicensesCatalogReadsRepoAndBundledFilesAndHandlesMissingDirectory()
    {
        var root = FindRepositoryRoot();
        var tempDir = Path.Combine(Path.GetTempPath(), "ew-licenses-" + Guid.NewGuid().ToString("N"));
        var licensesDir = Path.Combine(tempDir, "licenses");
        Directory.CreateDirectory(licensesDir);
        try
        {
            File.Copy(Path.Combine(root, "LICENSE"), Path.Combine(licensesDir, "LICENSE-GPLv3.txt"));
            File.Copy(Path.Combine(root, "THIRD-PARTY-NOTICES.md"), Path.Combine(licensesDir, "THIRD-PARTY-NOTICES.md"));

            var gpl = OpenSourceLicensesCatalog.Load(OpenSourceLicenseDocumentKind.Gpl3, tempDir);
            Assert.Equal("GNU General Public License (GPL-3.0)", gpl.Title);
            Assert.Contains("GNU GENERAL PUBLIC LICENSE", gpl.BodyText, StringComparison.Ordinal);

            var notices = OpenSourceLicensesCatalog.Load(OpenSourceLicenseDocumentKind.ThirdPartyNotices, tempDir);
            Assert.Equal("Third-Party Notices & Model Licenses", notices.Title);
            Assert.Contains("# Third-party notices", notices.BodyText, StringComparison.Ordinal);
            Assert.Contains("NAudio.Core", notices.BodyText, StringComparison.Ordinal);

            var missingDir = Path.Combine(tempDir, "missing");
            Directory.CreateDirectory(missingDir);
            var fallback = OpenSourceLicensesCatalog.Load(OpenSourceLicenseDocumentKind.Gpl3, missingDir);
            Assert.Contains("License information is not available in", fallback.BodyText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return current!.FullName;
    }
}
