using System.Xml.Linq;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave13BWhatsNewAndUpdateNudgeTests
{
    private static readonly char EmDash = (char)0x2014;
    private static readonly char EnDash = (char)0x2013;
    private static readonly string[] KnownTwoPatchFeed = ["0.19.0.2", "0.19.0.5"];
    private static readonly string[] ExpectedSectionIds =
    [
        "new-in-this-version",
        "enviousmeet",
        "ranked-search",
        "chatgpt-and-polish",
        "transcribe-file-subtitles",
        "audio-shortcuts-craft",
    ];
    private static readonly string[] ExpectedPublicEvents =
    [
        "DiagnosticsExportCompleted",
        "SpeedCheckRequested",
        "StartupToggleRequested",
        "UpdateApplyRequested",
        "UpdateCheckRequested",
    ];
    private static readonly string[] RequiredShowcaseTopics =
    [
        "Dual-track",
        "22 browser",
        "Google Voice",
        "Live Words",
        "Follow call mute",
        "AI summaries",
        "Control+F",
        "Highlight rings",
        "Sign in with ChatGPT",
        "Faster Polish",
        "EG-1",
        "Spoken Punctuation",
        "Single drop",
        "Cleaned",
        "Original",
        "SRT",
        "WebVTT",
        "Media ducking",
        "channel selection",
        "Bluetooth",
        "Unpolished",
        "translate",
        "Hold + Space",
        "Blocked words",
        "look-alike",
        "updates you choose",
    ];

    [Fact]
    public void UpdateUrgencyPolicyParsesAndComparesSemVerAndFourPartStoreVersions()
    {
        Assert.True(UpdateUrgencyPolicy.TryParseVersion("v0.19.0.0", out var v019));
        Assert.Equal("0.19.0", v019.ToDisplayString());
        Assert.Equal("0.19.0.0", v019.ToFourPartString());

        Assert.True(UpdateUrgencyPolicy.TryParseVersion("0.19.0.2+build42", out var v019Rev2));
        Assert.Equal("0.19.0.2", v019Rev2.ToDisplayString());

        Assert.True(UpdateUrgencyPolicy.TryCompareVersions("0.19.0-beta.2", "0.19.0-beta.10", out var betaCmp));
        Assert.True(betaCmp < 0);

        Assert.True(UpdateUrgencyPolicy.TryCompareVersions("0.19.0-beta.10", "0.19.0", out var preVsReleaseCmp));
        Assert.True(preVsReleaseCmp < 0);

        Assert.True(UpdateUrgencyPolicy.TryCompareVersions("0.19.0.0", "0.21.0.0", out var twoMinorBehindCmp));
        Assert.True(twoMinorBehindCmp < 0);

        Assert.False(UpdateUrgencyPolicy.TryParseVersion(null, out _));
        Assert.True(UpdateUrgencyPolicy.TryParseVersion("0.19", out var shortTwoPart));
        Assert.Equal("0.19.0", shortTwoPart.ToDisplayString());
        Assert.True(shortTwoPart == v019);
        Assert.True(v019 < v019Rev2);
        Assert.True(v019 <= v019Rev2);
        Assert.True(v019Rev2 > v019);
        Assert.True(v019Rev2 >= v019);
        Assert.False(UpdateUrgencyPolicy.TryParseVersion("not-a-version", out _));
        Assert.False(UpdateUrgencyPolicy.TryParseVersion("0.19.0-", out _));
        Assert.Equal("0.21.0", UpdateUrgencyPolicy.FormatDisplayVersion("0.21.0.0"));
    }

    [Fact]
    public void UpdateUrgencyPolicyComputesNormalVsTwoPlusBehindRecommendation()
    {
        var oneBehind = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.20.0.0",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.True(oneBehind.ShouldShowBanner);
        Assert.Equal(UpdateUrgency.Normal, oneBehind.Urgency);
        Assert.Equal(1, oneBehind.VersionsBehind);
        Assert.Equal("Update available", oneBehind.Title);
        Assert.Equal("Update now", oneBehind.PrimaryActionLabel);
        Assert.Equal("Later", oneBehind.DismissActionLabel);
        Assert.Contains("0.20.0", oneBehind.Message, StringComparison.Ordinal);

        var twoBehind = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.21.0.0",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.True(twoBehind.ShouldShowBanner);
        Assert.Equal(UpdateUrgency.RecommendedWhenTwoPlusBehind, twoBehind.Urgency);
        Assert.Equal(2, twoBehind.VersionsBehind);
        Assert.Equal("Update recommended", twoBehind.Title);
        Assert.Contains("2 versions behind", twoBehind.Message, StringComparison.Ordinal);
        Assert.Contains("0.21.0", twoBehind.Message, StringComparison.Ordinal);

        var twoPatchFeed = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.19.0.5",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false,
            knownVersions: KnownTwoPatchFeed);

        Assert.Equal(UpdateUrgency.RecommendedWhenTwoPlusBehind, twoPatchFeed.Urgency);
        Assert.Equal(2, twoPatchFeed.VersionsBehind);

        var upToDate = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.21.0.0",
            targetVersion: "0.21.0.0",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.False(upToDate.ShouldShowBanner);
        Assert.Equal(UpdateUrgency.None, upToDate.Urgency);

        var installing = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.21.0.0",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.Installing,
            installInProgress: true);

        Assert.False(installing.ShouldShowBanner);
    }

    [Fact]
    public void UpdateUrgencyPolicyLaterSnoozeDismissesUntilStrictlyNewerVersionOrNextLaunch()
    {
        var dismissKey = UpdateUrgencyPolicy.NormalizeDismissKey("0.21.0.0");

        var sameVersion = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.21.0.0",
            dismissedVersionKey: dismissKey,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.False(sameVersion.ShouldShowBanner);

        var olderVersion = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.20.0.0",
            dismissedVersionKey: dismissKey,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.False(olderVersion.ShouldShowBanner);

        var newerVersion = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.22.0.0",
            dismissedVersionKey: dismissKey,
            latestStatus: UpdateOperationStatus.UpdateAvailable,
            installInProgress: false);

        Assert.True(newerVersion.ShouldShowBanner);
        Assert.Equal("0.22.0", newerVersion.DisplayVersion);

        var pendingKey = UpdateUrgencyPolicy.NormalizeDismissKey(null);
        Assert.True(UpdateUrgencyPolicy.IsDismissedForVersion(null, pendingKey));
        Assert.False(UpdateUrgencyPolicy.IsDismissedForVersion("0.21.0.0", pendingKey));
        Assert.False(UpdateUrgencyPolicy.IsDismissedForVersion("0.21.0.0", null));
    }

    [Fact]
    public void UpdateUrgencyPolicyKeepsBannerCalmDuringBusyRefusalsAndProvidesTransientNotices()
    {
        var whileRecordingMeeting = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: "0.21.0.0",
            dismissedVersionKey: null,
            latestStatus: UpdateOperationStatus.BusyRecordingMeeting,
            installInProgress: false);

        Assert.True(whileRecordingMeeting.ShouldShowBanner);
        Assert.Equal(UpdateUrgency.RecommendedWhenTwoPlusBehind, whileRecordingMeeting.Urgency);
        Assert.Contains("2 versions behind", whileRecordingMeeting.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("deferred", whileRecordingMeeting.Message, StringComparison.Ordinal);

        Assert.Equal("The update was deferred while you were dictating. When you're ready, choose Update now.", UpdateUrgencyPolicy.ResolveBusyMessage(UpdateOperationStatus.BusyDictating));
        Assert.Equal("The update was deferred while a file was being transcribed. When you're ready, choose Update now.", UpdateUrgencyPolicy.ResolveBusyMessage(UpdateOperationStatus.BusyTranscribingFile));
        Assert.Equal("The update was deferred while a meeting was being recorded. When you're ready, choose Update now.", UpdateUrgencyPolicy.ResolveBusyMessage(UpdateOperationStatus.BusyRecordingMeeting));
        Assert.Null(UpdateUrgencyPolicy.ResolveBusyMessage(UpdateOperationStatus.UpdateAvailable));

        var notPackagedNotice = UpdateUrgencyPolicy.ResolveBannerOutcomeNotice(UpdateOperationStatus.NotPackaged, isStoreInstalled: false);
        Assert.NotNull(notPackagedNotice);
        Assert.False(notPackagedNotice.Value.IsWarning);

        var failedStoreNotice = UpdateUrgencyPolicy.ResolveBannerOutcomeNotice(UpdateOperationStatus.Failed, isStoreInstalled: true);
        Assert.NotNull(failedStoreNotice);
        Assert.True(failedStoreNotice.Value.IsWarning);
    }

    [Fact]
    public void UpdateUrgencyPolicyUatOverrideIsStrictlyInactiveWhenUnsetAndActivatesRecommendedPromptWhenSetToTwo()
    {
        Assert.False(UpdateUrgencyPolicy.TryReadUatBehindCount(null, out _));
        Assert.False(UpdateUrgencyPolicy.TryReadUatBehindCount(string.Empty, out _));
        Assert.False(UpdateUrgencyPolicy.TryReadUatBehindCount("0", out _));
        Assert.False(UpdateUrgencyPolicy.TryReadUatBehindCount("-2", out _));
        Assert.False(UpdateUrgencyPolicy.TryReadUatBehindCount("two", out _));
        Assert.False(UpdateUrgencyPolicy.TryCreateUatUpdateResult("0.19.0.0", null, out _));

        Assert.True(UpdateUrgencyPolicy.TryCreateUatUpdateResult("0.19.0.0", "2", out var result));
        Assert.Equal(UpdateOperationStatus.UpdateAvailable, result.Status);
        Assert.Equal("0.21.0.0", result.Version);

        var banner = UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "0.19.0.0",
            targetVersion: result.Version,
            dismissedVersionKey: null,
            latestStatus: result.Status,
            installInProgress: false,
            uatBehindOverride: 2);

        Assert.True(banner.ShouldShowBanner);
        Assert.Equal(UpdateUrgency.RecommendedWhenTwoPlusBehind, banner.Urgency);
        Assert.Equal("Update recommended", banner.Title);
        Assert.Equal("Update now", banner.PrimaryActionLabel);
        Assert.Equal("Later", banner.DismissActionLabel);

        var settingsText = UpdateUrgencyPolicy.BuildSettingsUpdateStatusText(result, "0.19.0.0", uatBehindOverride: 2);
        Assert.Contains("Update recommended", settingsText, StringComparison.Ordinal);
        Assert.Contains("2 versions behind", settingsText, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatsNewPresentationShowcases2026ParityCapabilitiesInPlainEnglish()
    {
        var showcase = WhatsNewPresentation.BuildShowcase();
        Assert.Equal("Version 1.0.1", showcase.ReleaseVersionTitle);
        // Built on each call, so the rows are compared, not the lists that hold them.
        Assert.Equal(
            WhatsNewPresentation.GetHighlightSections().SelectMany(section => section.Items),
            showcase.Sections.SelectMany(section => section.Items));

        Assert.Equal(ExpectedSectionIds, showcase.Sections.Select(section => section.Id).ToArray());

        var allItems = showcase.Sections.SelectMany(section => section.Items).ToArray();
        Assert.Equal(allItems.Length, allItems.Select(item => item.Id).ToHashSet(StringComparer.Ordinal).Count);
        foreach (var item in allItems)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Glyph));
            Assert.False(string.IsNullOrWhiteSpace(item.Title));
            Assert.False(string.IsNullOrWhiteSpace(item.Description));
        }

        var combinedText = string.Join(
            '\n',
            new[] { showcase.ReleaseSummaryText }
                .Concat(showcase.Sections.Select(section => section.Heading))
                .Concat(allItems.Select(item => $"{item.Title}\n{item.Description}")));

        foreach (var topic in RequiredShowcaseTopics)
        {
            Assert.Contains(topic, combinedText, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(EmDash, combinedText);
        Assert.DoesNotContain(EnDash, combinedText);
    }

    [Fact]
    public void WhatsNewShowsTheVersionTheAppIsBuiltAs()
    {
        var app = Path.Combine(FindRepositoryRoot(), "src", "Production", "EnviousWispr.App");
        var built = XDocument.Load(Path.Combine(app, "EnviousWispr.App.csproj")).Descendants("Version").Single().Value;

        Assert.Equal(WhatsNewPresentation.CurrentVersionTitle, $"Version {built}");
        foreach (var page in new[]
        {
            Path.Combine(app, "Pages", "WhatsNewPageView.xaml"),
            Path.Combine(app, "Controls", "WhatsNewPopoverView.xaml"),
        })
        {
            Assert.Contains($"Text=\"Version {built}\"", File.ReadAllText(page), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Wave13BSourceFilesRespectModularityDashesAndUiContracts()
    {
        var root = FindRepositoryRoot();
        var touchedFiles = new[]
        {
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Distribution", "UpdateUrgencyPolicy.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "WhatsNewPresentation.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "WhatsNewPageView.xaml"),
            Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "WhatsNewPageView.xaml.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.App", "StoreUpdateService.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.DiagnosticsAndUpdates.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Architecture.Tests", "Wave13BWhatsNewAndUpdateNudgeTests.cs"),
        };

        foreach (var path in touchedFiles)
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotContain(EmDash, source);
            Assert.DoesNotContain(EnDash, source);
        }

        var whatsNewXaml = File.ReadAllText(touchedFiles[2]);
        var xamlDoc = XDocument.Parse(whatsNewXaml);
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var namedElements = xamlDoc.Descendants()
            .Select(element => (string?)element.Attribute(xNs + "Name"))
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("WhatsNewPage", namedElements);
        Assert.Contains("WhatsNewShowcasePanel", namedElements);
        Assert.Contains("WhatsNewBuildInfoText", namedElements);
        Assert.Contains("WhatsNewOpenUpdatesButton", namedElements);
        Assert.Contains("Inline History diary", whatsNewXaml, StringComparison.Ordinal);
        Assert.Contains("Version 1.0.1", whatsNewXaml, StringComparison.Ordinal);

        var whatsNewCodeBehind = File.ReadAllText(touchedFiles[3]);
        Assert.Contains("WhatsNewPresentation.BuildShowcase()", whatsNewCodeBehind, StringComparison.Ordinal);
        Assert.Contains("Detach()", whatsNewCodeBehind, StringComparison.Ordinal);

        var storeServiceSource = File.ReadAllText(touchedFiles[4]);
        Assert.Contains("UpdateUrgencyPolicy.TryCreateUatUpdateResult", storeServiceSource, StringComparison.Ordinal);
        Assert.Contains("UpdateUrgencyPolicy.TryReadUatBehindCount", storeServiceSource, StringComparison.Ordinal);

        var diagnosticsPath = touchedFiles[5];
        var diagnosticsLines = File.ReadAllLines(diagnosticsPath);
        Assert.True(diagnosticsLines.Length < 950, $"MainWindow.DiagnosticsAndUpdates.cs grew to {diagnosticsLines.Length} lines.");

        var diagnosticsSource = string.Join('\n', diagnosticsLines);
        Assert.Contains("UpdateUrgencyBanner", diagnosticsSource, StringComparison.Ordinal);
        Assert.Contains("UpdateUrgencyNowButton", diagnosticsSource, StringComparison.Ordinal);
        Assert.Contains("UpdateUrgencyLaterButton", diagnosticsSource, StringComparison.Ordinal);
        Assert.Contains("UnregisterPropertyChangedCallback", diagnosticsSource, StringComparison.Ordinal);
        Assert.Contains("SetLiveRegion", diagnosticsSource, StringComparison.Ordinal);
        Assert.Contains("Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite", diagnosticsSource, StringComparison.Ordinal);

        var tree = CSharpSyntaxTree.ParseText(diagnosticsSource);
        var mainWindowDecl = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(decl => decl.Identifier.ValueText == "MainWindow");
        var publicEvents = mainWindowDecl.Members.OfType<EventFieldDeclarationSyntax>()
            .Where(evt => evt.Modifiers.Any(m => m.ValueText == "public"))
            .SelectMany(evt => evt.Declaration.Variables.Select(v => v.Identifier.ValueText))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedPublicEvents, publicEvents);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
