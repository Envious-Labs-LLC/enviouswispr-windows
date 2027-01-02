using System.Xml.Linq;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMAppWiringTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void SummariesTabIncludesEgMCardOutsideTheEngineListWithBrandTokensAndZeroDashes()
    {
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var meetingsXamlPath = Path.Combine(appRoot, "Pages", "MeetingSummariesView.xaml");
        var meetingsXaml = File.ReadAllText(meetingsXamlPath);
        Assert.DoesNotContain('\u2014', meetingsXaml);
        Assert.DoesNotContain('\u2013', meetingsXaml);

        var doc = XDocument.Load(meetingsXamlPath);
        var named = doc.Descendants()
            .Where(e => e.Attribute(XamlNamespace + "Name") is not null)
            .ToDictionary(e => (string)e.Attribute(XamlNamespace + "Name")!, e => e, StringComparer.Ordinal);

        Assert.True(named.TryGetValue("MeetingSummaryChoicesPanel", out var choicesPanel));
        Assert.True(named.TryGetValue("MeetingSummaryEgMCard", out var egmCard));
        Assert.Equal("Collapsed", (string?)egmCard.Attribute("Visibility"));
        // Always on the page for the chosen engine, not behind Change.
        Assert.DoesNotContain(egmCard, choicesPanel.Descendants());
        Assert.Contains(egmCard, named["MeetingSummarySetupPanel"].Descendants());

        foreach (var controlName in new[]
                 {
                     "MeetingSummaryEgMTitleText",
                     "MeetingSummaryEgMSubtitleText",
                     "MeetingSummaryEgMSpecsText",
                     "MeetingSummaryEgMStatusChip",
                     "MeetingSummaryEgMStatusChipText",
                     "MeetingSummaryEgMDetailText",
                     "MeetingSummaryEgMProgressRow",
                     "MeetingSummaryEgMProgress",
                     "MeetingSummaryEgMProgressText",
                     "MeetingSummaryEgMDownloadButton",
                     "MeetingSummaryEgMCancelButton",
                     "MeetingSummaryEgMRemoveButton",
                     "MeetingSummaryEgMNoticeText",
                 })
        {
            Assert.True(named.ContainsKey(controlName), $"Missing control '{controlName}' in MeetingSummariesView.xaml.");
        }

        // EG-M must never appear in dictation AI Polish UI.
        var aiPolishXaml = File.ReadAllText(Path.Combine(appRoot, "Pages", "Settings", "AiPolishSectionView.xaml"));
        var aiPolishCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.AiPolish.cs"));
        Assert.DoesNotContain("PolishProvider.EgM", aiPolishCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MeetingSummaryEgM", aiPolishXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AppMeetingsAndModelDeliveryWireRamGateStoreResolutionLifecycleAndProgress()
    {
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");

        var appMeetings = File.ReadAllText(Path.Combine(appRoot, "App.Meetings.cs"));
        var appTray = File.ReadAllText(Path.Combine(appRoot, "App.TrayAndLifecycle.cs"));
        var appDelivery = File.ReadAllText(Path.Combine(appRoot, "App.ModelDelivery.cs"));
        var appDeliveryOps = File.ReadAllText(Path.Combine(appRoot, "App.ModelDelivery.Operations.cs"));
        var appXaml = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
        var hostContracts = File.ReadAllText(Path.Combine(appRoot, "Contracts", "MainWindowHostContracts.cs"));
        var hostBinder = File.ReadAllText(Path.Combine(appRoot, "Contracts", "MainWindowHostBinder.cs"));
        var mainEgM = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingEgM.cs"));
        var mainMeetings = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Meetings.cs"));
        var mainEngine = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingEngine.cs"));
        var mainSummaries = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingSummaries.cs"));
        var mainSummary = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingSummary.cs"));

        foreach (var content in new[]
                 {
                     appMeetings,
                     mainEgM,
                     mainMeetings,
                     mainEngine,
                     mainSummaries,
                     mainSummary,
                 })
        {
            Assert.DoesNotContain('\u2014', content);
            Assert.DoesNotContain('\u2013', content);
        }

        // Physical InstalledRamGb, never TotalRamGb for the EG-M memory gate.
        Assert.Contains("HardwareProfileSummary.GetCurrent().InstalledRamGb", appMeetings, StringComparison.Ordinal);
        Assert.DoesNotContain("TotalRamGb", appMeetings, StringComparison.Ordinal);
        Assert.DoesNotContain("TotalRamGb", mainEgM, StringComparison.Ordinal);

        // Exact manifest-based asset lookup without alphabetical wildcarding.
        Assert.Contains("OfflineModelStore.OpenActiveOfflineAsync(EgMModelCatalog.ModelId", appMeetings, StringComparison.Ordinal);
        Assert.Contains("EgMRuntimeLocator.IsModelDirectoryReady", appMeetings, StringComparison.Ordinal);
        Assert.Contains("EgMRuntimeLocator.TryResolveInDirectory", appMeetings, StringComparison.Ordinal);
        Assert.DoesNotContain("*.gguf", appMeetings, StringComparison.Ordinal);

        // App-owned runtime reuse, stop-before-delete, and fast shutdown terminate.
        Assert.Contains("new EgMServerManager(", appMeetings, StringComparison.Ordinal);
        Assert.Contains("ModelPackageCleaner.RemoveAsync", appMeetings, StringComparison.Ordinal);
        Assert.Contains("StopEgMServerBeforeDeleteAsync", appMeetings, StringComparison.Ordinal);
        Assert.Contains("TerminateEgMRuntimeImmediately", appMeetings, StringComparison.Ordinal);
        Assert.Contains("TerminateEgMRuntimeImmediately()", appTray, StringComparison.Ordinal);
        Assert.Contains("getCustomWords:", appMeetings, StringComparison.Ordinal);
        Assert.Contains("resolveProvider:", appMeetings, StringComparison.Ordinal);
        Assert.Contains("autoSummaries.WakeAsync()", appMeetings, StringComparison.Ordinal);

        // Model delivery hooks and host binder symmetry.
        Assert.Contains("RefreshEgMInventoryAsync()", appDelivery, StringComparison.Ordinal);
        Assert.Contains("EgMModelCatalog.IsModelId(_activeDownloadModelId)", appDeliveryOps, StringComparison.Ordinal);
        Assert.Contains("window.SetEgMDelivery(presentation)", appDeliveryOps, StringComparison.Ordinal);
        Assert.Contains("EgMModelDownloadRequested", hostContracts, StringComparison.Ordinal);
        Assert.Contains("EgMModelDownloadCancelRequested", hostContracts, StringComparison.Ordinal);
        Assert.Contains("EgMModelRemoveRequested", hostContracts, StringComparison.Ordinal);
        Assert.Contains("RefreshEgMInventoryRequested", hostContracts, StringComparison.Ordinal);
        Assert.Contains("_window.EgMModelDownloadRequested +=", hostBinder, StringComparison.Ordinal);
        Assert.Contains("_window.EgMModelDownloadRequested -=", hostBinder, StringComparison.Ordinal);
        Assert.Contains("OnEgMModelDownloadRequested", appXaml, StringComparison.Ordinal);

        // WinUI binding, model-row hiding for EG-M, and RAM rejection.
        Assert.Contains("provider != PolishProvider.EgM", mainSummaries, StringComparison.Ordinal);
        Assert.Contains("TryRejectUnsupportedEgMSelection", mainSummaries, StringComparison.Ordinal);
        Assert.Contains("MeetingEgMCardPresentation.Describe(", mainEgM, StringComparison.Ordinal);
        Assert.Contains("MeetingEgMCardPresentation.DescribeRemovalDialog(", mainEgM, StringComparison.Ordinal);
        Assert.Contains("CancelProvider(PolishProvider.EgM)", mainEgM, StringComparison.Ordinal);
        Assert.Contains("SetEgMOtherDownloadInFlight", mainEgM, StringComparison.Ordinal);
        Assert.DoesNotContain("_meetingSummaries.CancelAll()", mainEgM, StringComparison.Ordinal);
        Assert.Contains("EgMState: CurrentEgMModelState()", mainSummaries, StringComparison.Ordinal);

        // Line ceilings.
        Assert.True(File.ReadAllLines(Path.Combine(appRoot, "MainWindow.Meetings.cs")).Length <= 910);
        Assert.True(File.ReadAllLines(Path.Combine(appRoot, "MainWindow.MeetingEgM.cs")).Length <= 950);
        Assert.True(File.ReadAllLines(Path.Combine(appRoot, "MainWindow.MeetingEngine.cs")).Length < 950);
    }

    [Fact]
    public void UatHardwareOverrideBelow16GbBlocksEgMSelectionAndPresentation()
    {
        var previous = Environment.GetEnvironmentVariable(HardwareProfileSummary.UatHardwareProfileEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(HardwareProfileSummary.UatHardwareProfileEnvVar, "ram=8");
            var profile = HardwareProfileSummary.GetCurrent();
            Assert.Equal(8d, profile.InstalledRamGb);
            Assert.False(EgMModelCatalog.IsRamSupported(profile.InstalledRamGb));

            var state = new EgMModelState(
                IsInstalled: false,
                CanRemove: false,
                HasBundledManifest: true,
                HasServerExecutable: true,
                IsRamSupported: EgMModelCatalog.IsRamSupported(profile.InstalledRamGb),
                InstalledRamGb: profile.InstalledRamGb);

            var card = MeetingEgMCardPresentation.Describe(state);
            Assert.True(card.IsBlockedByMemory);
            Assert.Equal("Requires 16 GB memory", card.StatusText);
            Assert.False(card.DownloadButtonEnabled);

            var settingsCard = MeetingSummaryCardPresentation.DescribeSettings(
                new MeetingSummaryReadinessContext(
                    PolishProvider.EgM,
                    SummaryModelId: null,
                    IsOllamaEndpointValid: false,
                    HasCloudCredential: false,
                    EgMState: state));
            Assert.Equal("Unavailable", settingsCard.StatusBadgeText);
            Assert.Contains("Requires 16 GB memory", settingsCard.DetailText, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(HardwareProfileSummary.UatHardwareProfileEnvVar, previous);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
