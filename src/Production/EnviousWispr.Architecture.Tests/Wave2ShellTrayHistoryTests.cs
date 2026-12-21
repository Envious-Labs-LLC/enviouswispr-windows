using System.Collections.ObjectModel;
using System.Windows.Forms;
using System.Xml.Linq;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Lifecycle;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Regression and contract coverage for Wave 2 Shell, Tray &amp; History UX refinement (#485).
/// </summary>
public sealed class Wave2ShellTrayHistoryTests
{
    private const string PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void TrayMenuMatchesMacHierarchyHidesEmptyPreviewCachesFiveFpsIconsAndAvoidsBlockingMicReads()
    {
        var previousContext = SynchronizationContext.Current;
        using var formsContext = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(formsContext);
        try
        {
            using var tray = new WindowsTrayIcon();
            Assert.Equal(200, WindowsTrayIcon.SweepTimerIntervalMs);

            var helpRequested = false;
            var quickAddRequested = false;
            tray.HelpCenterRequested += () => helpRequested = true;
            tray.AddToDictionaryRequested += () => quickAddRequested = true;

            var emptyTexts = tray.VisibleMenuItemTexts;
            Assert.DoesNotContain("No dictation yet", emptyTexts);
            Assert.DoesNotContain("Copy last dictation", emptyTexts);
            Assert.DoesNotContain("Settings", emptyTexts);
            Assert.DoesNotContain("Exit EnviousWispr", emptyTexts);
            Assert.False(tray.IsLastPreviewVisible);
            Assert.False(tray.PasteLastEnabled);

            var openIdx = IndexOfText(emptyTexts, "Open EnviousWispr");
            var recordIdx = IndexOfText(emptyTexts, "Start Recording");
            var transcribeIdx = IndexOfText(emptyTexts, "Transcribe a File...");
            var meetingIdx = IndexOfText(emptyTexts, "Record a meeting");
            var addDictIdx = IndexOfText(emptyTexts, "Add to Dictionary...");
            var pasteIdx = IndexOfText(emptyTexts, "Paste Last Dictation");
            var micIdx = IndexOfText(emptyTexts, "Microphone");
            var appIdx = IndexOfText(emptyTexts, "Appearance");
            var updateIdx = IndexOfText(emptyTexts, "Check for Updates...");
            var helpIdx = IndexOfText(emptyTexts, "Help Center");
            var quitIdx = IndexOfText(emptyTexts, "Quit EnviousWispr");

            Assert.True(openIdx >= 2 && openIdx < recordIdx);
            Assert.True(recordIdx < transcribeIdx && transcribeIdx < meetingIdx);
            Assert.True(meetingIdx < addDictIdx && addDictIdx < pasteIdx);
            Assert.True(pasteIdx < micIdx && micIdx < appIdx);
            Assert.True(appIdx < updateIdx && updateIdx < helpIdx && helpIdx < quitIdx);

            Assert.True(tray.TryInvokeMenuItemForTest("Help Center"));
            Assert.True(helpRequested);
            Assert.True(tray.TryInvokeMenuItemForTest("Add to Dictionary..."));
            Assert.True(quickAddRequested);

            tray.SetLastDictationPreview("Hello world");
            Assert.True(tray.IsLastPreviewVisible);
            Assert.True(tray.PasteLastEnabled);
            Assert.Contains("Hello world", tray.LastPreviewText, StringComparison.Ordinal);

            tray.SetLastDictationPreview(null);
            Assert.False(tray.IsLastPreviewVisible);
            Assert.False(tray.PasteLastEnabled);

            var cacheBefore = tray.CachedIconCount;
            tray.SetState(TrayIconState.Processing);
            tray.SetState(TrayIconState.Idle);
            tray.SetState(TrayIconState.Processing);
            Assert.True(tray.CachedIconCount >= cacheBefore);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        var root = FindRepositoryRoot();
        var trayLifecycle = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs"));
        Assert.DoesNotContain(".GetAwaiter().GetResult()", trayLifecycle, StringComparison.Ordinal);
        Assert.Contains("HandleQuickAddAsync", trayLifecycle, StringComparison.Ordinal);
        Assert.Contains("TrayMenuFormatting.HelpCenterUrl", trayLifecycle, StringComparison.Ordinal);
    }

    [Fact]
    public void QuietButtonIsNeutralHairlineWhileShellAndChromeAvoidDependentAnimations()
    {
        var root = FindRepositoryRoot();
        var appDir = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var controlsDoc = XDocument.Load(Path.Combine(appDir, "Theme", "Controls.xaml"));

        var quietStyle = controlsDoc.Descendants(XName.Get("Style", PresentationNamespace))
            .Single(s => (string?)s.Attribute(XName.Get("Key", XamlNamespace)) == "BrandQuietButtonStyle");
        var setters = quietStyle.Elements(XName.Get("Setter", PresentationNamespace))
            .ToDictionary(s => (string)s.Attribute("Property")!, s => (string?)s.Attribute("Value"), StringComparer.Ordinal);
        Assert.Equal("{ThemeResource BrandCardBgBrush}", setters["Background"]);
        Assert.Equal("{ThemeResource BrandCardBorderBrush}", setters["BorderBrush"]);
        Assert.Equal("{ThemeResource BrandTextPrimaryBrush}", setters["Foreground"]);
        Assert.False(setters.ContainsKey("Template"));

        var mainDoc = XDocument.Load(Path.Combine(appDir, "MainWindow.xaml"));
        var dictionaryNav = mainDoc.Descendants()
            .Single(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "DictionaryNavItem");
        Assert.Equal("Dictionary", (string?)dictionaryNav.Attribute("Content"));

        var meetingsNav = mainDoc.Descendants()
            .Single(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "MeetingsNavItem");
        Assert.DoesNotContain("ContentTemplate", meetingsNav.ToString(), StringComparison.Ordinal);

        var polishNav = mainDoc.Descendants()
            .Single(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "AiPolishNavItem");
        Assert.DoesNotContain("ContentTemplate", polishNav.ToString(), StringComparison.Ordinal);

        var meetingsTemplate = mainDoc.Descendants(XName.Get("DataTemplate", PresentationNamespace))
            .Single(e => (string?)e.Attribute(XName.Get("Key", XamlNamespace)) == "MeetingsNavItemTemplate");
        Assert.Contains("BETA", meetingsTemplate.ToString(), StringComparison.Ordinal);

        var polishTemplate = mainDoc.Descendants(XName.Get("DataTemplate", PresentationNamespace))
            .Single(e => (string?)e.Attribute(XName.Get("Key", XamlNamespace)) == "AiPolishNavItemTemplate");
        Assert.Contains("Set up", polishTemplate.ToString(), StringComparison.Ordinal);

        var shellCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.Shell.cs"));
        Assert.Contains("#if !DEBUG", shellCs, StringComparison.Ordinal);
        Assert.Contains("DiagnosticsNavItem.Visibility = Visibility.Collapsed", shellCs, StringComparison.Ordinal);
        Assert.Contains("WhatsNewPopoverView", shellCs, StringComparison.Ordinal);
        Assert.Contains("TabStripLayoutCache", shellCs, StringComparison.Ordinal);
        Assert.Contains("TwoClusterLayoutCache", shellCs, StringComparison.Ordinal);

        var diagnosticsCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.DiagnosticsAndUpdates.cs"));
        Assert.Contains("FeedbackPopoverView", diagnosticsCs, StringComparison.Ordinal);
        Assert.DoesNotContain("new FeedbackDialog", diagnosticsCs, StringComparison.Ordinal);

        var chromeCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.ChromeAndFeedback.cs"));
        Assert.DoesNotContain("EnableDependentAnimation", chromeCs, StringComparison.Ordinal);

        var searchCs = File.ReadAllText(Path.Combine(appDir, "MainWindow.SettingsSearch.cs"));
        Assert.Contains("BrandSearchPopupWidth", searchCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqliteHistoryStoreSupportsAppFilterAndIncrementalReconciliationPreservesExistingRows()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ew-wave2-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            var now = DateTimeOffset.UtcNow;
            var e1 = DictationHistoryEntry.Create(now.AddMinutes(-3), "Slack message", "parakeet", false, true, targetAppName: "Slack");
            var e2 = DictationHistoryEntry.Create(now.AddMinutes(-2), "Code review comment", "parakeet", false, true, targetAppName: "Visual Studio Code");
            var e3 = DictationHistoryEntry.Create(now.AddMinutes(-1), "Second Slack note", "parakeet", false, true, targetAppName: "Slack");

            await store.AddAsync(e1, 30, now);
            await store.AddAsync(e2, 30, now);
            await store.AddAsync(e3, 30, now);

            var apps = await store.QueryDistinctTargetAppsAsync(HistoryEntryKindFilter.Dictation, 30, now);
            Assert.Equal(["Slack", "Visual Studio Code"], apps);

            var slackPage = await store.QueryPageAsync(new HistoryPageQuery(
                30, now, 20, string.Empty, HistoryEntryKindFilter.Dictation, AppName: "slack"));
            Assert.Equal(2, slackPage.TotalMatchingCount);
            Assert.All(slackPage.Entries, entry => Assert.Equal("Slack", entry.TargetAppName));

            // Incremental O(1) reconciliation check: prepending a new row inserts without mutating tail items.
            var day = DateOnly.FromDateTime(now.Date);
            var headerOld = new HistoryDayHeader(day, "Today", null, "Today", "Today, 2 items");
            var headerNew = new HistoryDayHeader(day, "Today", null, "Today", "Today, 3 items");
            var row1 = e1.Id;
            var row2 = e2.Id;
            var row3 = e3.Id;

            var collection = new ObservableCollection<object> { headerOld, row2, row1 };
            var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            collection.CollectionChanged += (_, args) => actions.Add(args.Action);

            HistoryDiaryPresentation.ReconcileRows<object>(
                collection,
                [headerNew, row3, row2, row1],
                static row => row is HistoryDayHeader h ? h.Day : row,
                static (a, b) => Equals(a, b));

            Assert.Equal(new object[] { headerNew, row3, row2, row1 }, collection.ToArray());
            Assert.DoesNotContain(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, actions);
            Assert.Equal(2, actions.Count); // 1 header replace + 1 single Insert for row3; row2 and row1 untouched.

            // Leading removal/filtering check: [A, B, C] -> [B, C] removes only A without disturbing B or C.
            actions.Clear();
            var filteredCollection = new ObservableCollection<object> { row3, row2, row1 };
            filteredCollection.CollectionChanged += (_, args) => actions.Add(args.Action);
            HistoryDiaryPresentation.ReconcileRows<object>(
                filteredCollection,
                [row2, row1],
                static row => row,
                static (a, b) => Equals(a, b));
            Assert.Equal(new object[] { row2, row1 }, filteredCollection.ToArray());
            Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove], actions);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static int IndexOfText(IReadOnlyList<string> items, string target)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i], target, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
