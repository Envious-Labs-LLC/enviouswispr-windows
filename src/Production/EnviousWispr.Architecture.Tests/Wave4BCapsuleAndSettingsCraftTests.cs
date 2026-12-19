using System.Globalization;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave4BCapsuleAndSettingsCraftTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void EgOneCompactHeadingAndUsageSentenceMatchMockParity()
    {
        var gib = EgOneMemoryFacts.BytesPerGiB;
        var liveUsed = (ulong)Math.Round(43.3 * gib);
        var heading = EgOneMemoryBarPresentation.FormatCompactPcMemoryHeading(
            64d,
            new SystemMemoryReading(64UL * gib, liveUsed));

        Assert.Equal("This PC \u00B7 43.3 of 64 GB in use (68%)", heading);
        Assert.Equal("This PC \u00B7 32 GB RAM", EgOneMemoryBarPresentation.FormatCompactPcMemoryHeading(32d, null));
        Assert.Equal("This PC \u00B7 Local memory", EgOneMemoryBarPresentation.FormatCompactPcMemoryHeading(0d, null));

        var inactive = EgOneMemoryBarPresentation.Describe(
            EgOneModelCatalog.FullId,
            "EG-1",
            64UL * gib,
            liveUsed,
            EgOneServerActivity.Inactive,
            isLightest: false);
        Assert.Equal(
            "73% of memory in use with this model",
            EgOneMemoryBarPresentation.FormatMemoryUsageSentence(inactive, isInUse: false, "~3.4 GB"));

        var active = EgOneMemoryBarPresentation.Describe(
            EgOneModelCatalog.FullId,
            "EG-1",
            64UL * gib,
            liveUsed,
            EgOneServerActivity.Ready,
            isLightest: false);
        Assert.Equal(
            "68% of memory in use now",
            EgOneMemoryBarPresentation.FormatMemoryUsageSentence(active, isInUse: true, "~3.4 GB"));

        var fallback = EgOneMemoryBarPresentation.Describe(
            EgOneModelCatalog.MiniId,
            "EG-1 Mini",
            64UL * gib,
            null,
            EgOneServerActivity.Inactive,
            isLightest: false);
        Assert.Equal(
            "~1.6 GB model memory",
            EgOneMemoryBarPresentation.FormatMemoryUsageSentence(fallback, isInUse: false, "~1.6 GB"));
    }

    [Fact]
    public void DescribeEgOneCardExposesInUsePillMetricsAndMoreMenuActions()
    {
        var gib = EgOneMemoryFacts.BytesPerGiB;
        var installedInUse = EnginePolishPresentation.DescribeEgOneCard(
            EgOneModelCatalog.MiniId,
            selectedModelId: EgOneModelCatalog.MiniId,
            recommendedModelId: EgOneModelCatalog.MiniId,
            state: new EgOneModelState(
                EgOneModelCatalog.MiniId,
                IsInstalled: true,
                CanRemove: true,
                HasBundledManifest: true,
                DeliveryStage: SpeechModelDelivery.Installed,
                BundleSizeText: "1.4 GB",
                InstalledVersion: "1.3"),
            otherDownloadInFlight: false,
            serverExecutableExists: true,
            totalPhysicalMemoryBytes: 32UL * gib,
            systemUsedMemoryBytes: 16UL * gib);

        Assert.True(installedInUse.ShowInUsePill);
        Assert.False(installedInUse.ShowRecommendedPill);
        Assert.Equal("96%", installedInUse.EnglishScoreText);
        Assert.Equal("82%", installedInUse.InternationalScoreText);
        Assert.Equal("~55 ms", installedInUse.PolishTimeText);
        Assert.Equal("~1.6 GB", installedInUse.CompactMemoryText);
        Assert.Equal("Installed \u00B7 v1.3 \u00B7 1.4 GB", installedInUse.CompactFooterText);
        Assert.True(installedInUse.ShowMoreMenu);
        Assert.True(installedInUse.CanRefreshLive);
        Assert.True(installedInUse.CanRemoveMenu);

        var recommendedIdle = EnginePolishPresentation.DescribeEgOneCard(
            EgOneModelCatalog.FullId,
            selectedModelId: EgOneModelCatalog.MiniId,
            recommendedModelId: EgOneModelCatalog.FullId,
            state: new EgOneModelState(
                EgOneModelCatalog.FullId,
                IsInstalled: true,
                CanRemove: true,
                HasBundledManifest: true,
                DeliveryStage: SpeechModelDelivery.Installed,
                BundleSizeText: "3.0 GB"),
            otherDownloadInFlight: false,
            serverExecutableExists: true);

        Assert.False(recommendedIdle.ShowInUsePill);
        Assert.True(recommendedIdle.ShowRecommendedPill);
        Assert.Equal("Installed \u00B7 3.0 GB", recommendedIdle.CompactFooterText);
        Assert.True(recommendedIdle.ShowMoreMenu);
        Assert.False(recommendedIdle.CanRefreshLive);
        Assert.True(recommendedIdle.CanRemoveMenu);
    }

    [Fact]
    public void LocalDictationAudioArchiveMeasuresStorageAndRespectsExportProtectionOnClear()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ew-wave4b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var archive = new LocalDictationAudioArchive(tempRoot);
            var emptySnapshot = archive.GetStorageSnapshot();
            Assert.Equal(0, emptySnapshot.RecordingCount);
            Assert.Equal(0L, emptySnapshot.TotalBytes);

            var entryId = Guid.NewGuid();
            var saved = archive.SaveForEntry(entryId, new CapturedAudio(DictationSessionId.Create(), new float[1_600], 16_000, 1));
            Assert.NotNull(saved);

            File.WriteAllText(Path.Combine(tempRoot, "ignored.tmp"), "ignore");
            var snapshot = archive.GetStorageSnapshot();
            Assert.Equal(1, snapshot.RecordingCount);
            Assert.True(snapshot.TotalBytes > 0L);

            using (archive.BeginExportProtection(saved!.FileName))
            {
                Assert.False(archive.TryClearAllRespectingExports(out var exportInProgress, out var busyError));
                Assert.True(exportInProgress);
                Assert.Null(busyError);
                Assert.NotNull(archive.ResolveExistingPath(saved.FileName));
            }

            Assert.True(archive.TryClearAllRespectingExports(out var afterExportInProgress, out var clearError));
            Assert.False(afterExportInProgress);
            Assert.Null(clearError);
            var afterSnapshot = archive.GetStorageSnapshot();
            Assert.Equal(0, afterSnapshot.RecordingCount);
            Assert.Equal(0L, afterSnapshot.TotalBytes);

            var lockedEntry = archive.SaveForEntry(Guid.NewGuid(), new CapturedAudio(DictationSessionId.Create(), new float[1_600], 16_000, 1));
            var unlockedEntry = archive.SaveForEntry(Guid.NewGuid(), new CapturedAudio(DictationSessionId.Create(), new float[1_600], 16_000, 1));
            Assert.NotNull(lockedEntry);
            Assert.NotNull(unlockedEntry);
            var staleTmpPath = Path.Combine(tempRoot, "stale.deltmp");
            File.WriteAllText(staleTmpPath, "temp");

            var lockedPath = archive.ResolveExistingPath(lockedEntry!.FileName)!;
            var unlockedPath = archive.ResolveExistingPath(unlockedEntry!.FileName)!;
            using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var clearedAll = archive.TryClearAllRespectingExports(out var partialExportBusy, out var partialError);
                Assert.False(partialExportBusy);
                if (OperatingSystem.IsWindows())
                {
                    Assert.False(clearedAll);
                    Assert.NotNull(partialError);
                    Assert.True(File.Exists(lockedPath));
                }

                Assert.False(File.Exists(unlockedPath));
                Assert.False(File.Exists(staleTmpPath));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void AudioStoragePresentationFormatsUsageAndConfirmationSafely()
    {
        var empty = AudioStoragePresentation.Present(
            new DictationAudioStorageSnapshot(0, 0, BudgetBytes: 512L * 1024 * 1024),
            CultureInfo.InvariantCulture);
        Assert.False(empty.HasRecordings);
        Assert.Equal(0d, empty.UsagePercent);
        Assert.Equal("No saved dictation recordings on this PC.", empty.SummaryText);

        const long fourteenMb = 14L * 1024 * 1024 + 200_000L;
        var used = AudioStoragePresentation.Present(
            new DictationAudioStorageSnapshot(12, fourteenMb, BudgetBytes: 512L * 1024 * 1024),
            CultureInfo.InvariantCulture);
        Assert.True(used.HasRecordings);
        Assert.True(used.UsagePercent is > 2d and < 4d);
        Assert.Contains("12 recordings", used.SummaryText, StringComparison.Ordinal);
        Assert.Contains("MB", used.SummaryText, StringComparison.Ordinal);
        Assert.Contains("transcript text stays", used.DeleteDialogMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\u2014', used.SummaryText);
        Assert.DoesNotContain('\u2013', used.SummaryText);
    }

    [Fact]
    public void SettingsAndOverlayMarkupMatchWave4BParityContracts()
    {
        var root = FindRepositoryRoot();
        var mainWindowDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var overlayDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "DictationOverlayWindow.xaml"));
        var overlayCode = AppXamlSources.LoadOverlayCodeText(root);
        var audioCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AudioAndChimes.cs"));
        var speechCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.SpeechEngine.cs"));
        var shellCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Shell.cs"));

        Assert.Contains(
            mainWindowDoc.Descendants(),
            el => el.Name.LocalName == "TextBlock"
                && (string?)el.Attribute("Text") == "A compact pill with the rainbow mark and a timer. Turns Live Preview off.");
        Assert.Contains(
            mainWindowDoc.Descendants(),
            el => el.Name.LocalName == "TextBlock"
                && (string?)el.Attribute("Text") == "CHOOSE AN EG-1 MODEL");
        Assert.Contains(
            mainWindowDoc.Descendants(),
            el => el.Name.LocalName == "TextBlock"
                && (string?)el.Attribute("Text") == "CHOOSE A SOUND");
        Assert.Contains(
            mainWindowDoc.Descendants(),
            el => el.Name.LocalName == "TextBlock"
                && (string?)el.Attribute("Text") == "RECORDINGS");

        foreach (var expectedName in new[]
        {
            "EgOneFullInUseBadge",
            "EgOneFullMoreButton",
            "EgOneFullRefreshMenuItem",
            "EgOneFullRemoveMenuItem",
            "EgOneMiniInUseBadge",
            "EgOneMiniMoreButton",
            "EgOneMicroInUseBadge",
            "EgOneMicroMoreButton",
            "EgOneSharedMemoryFooterGrid",
            "EgOneMeasuredOnText",
            "ChimeSummaryHeaderCard",
            "ChimeSelectedNameText",
            "ChimeSelectedStatusText",
            "ChimeHeaderWaveformPanel",
            "LivePreviewWhisperMoreButton",
            "RemoveLivePreviewWhisperMenuItem",
            "RecordingsStorageSummaryText",
            "RecordingsStorageProgressBar",
            "FreeUpRecordingsSpaceButton",
            "RecordingsStorageNoticeText",
        })
        {
            Assert.NotNull(FindNamedElement(mainWindowDoc, expectedName));
        }

        Assert.NotNull(FindNamedElement(overlayDoc, "CapsuleHandsFreeLock"));
        Assert.Contains("ClassicCapsuleHeight = 34;", overlayCode, StringComparison.Ordinal);
        Assert.Contains("ClassicLipsSize = 27;", overlayCode, StringComparison.Ordinal);
        Assert.Contains("StopChimePreview()", audioCode, StringComparison.Ordinal);
        Assert.Contains("PlayPreview(", audioCode, StringComparison.Ordinal);
        Assert.Contains("playButton.Tapped += (_, args) => args.Handled = true;", audioCode, StringComparison.Ordinal);
        Assert.Contains("PreviewModelDownloadRequested?.Invoke();", speechCode, StringComparison.Ordinal);
        Assert.Contains("UppercaseEyebrowsIn(HistoryPage);", shellCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlayPreviewLeavesLiveStartCueUncanceledAndHonorsPreviewCancellation()
    {
        var sourceDir = Path.Combine(
            AppContext.BaseDirectory,
            RecordingSoundAssetCatalog.RelativeDirectory);
        var firstStopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<Exception>();
        var invocationCount = 0;

        using var player = new RecordingSoundCuePlayer(
            sourceDir,
            (_, _, ex) => failures.Add(ex),
            async (_, _) =>
            {
                var step = Interlocked.Increment(ref invocationCount);
                if (step == 1)
                {
                    firstStopEntered.TrySetResult(true);
                    await releaseFirstStop.Task.ConfigureAwait(false);
                }
                else if (step == 4)
                {
                    sentinelCompleted.TrySetResult(true);
                }
            });

        Assert.True(player.Play(RecordingSoundPairing.WhisperTick, RecordingSoundMoment.Stop));
        await firstStopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var previewCts = new CancellationTokenSource();
        using var canceledPreviewCts = new CancellationTokenSource();

        Assert.True(player.Play(RecordingSoundPairing.WhisperTick, RecordingSoundMoment.Start));
        Assert.True(player.PlayPreview(RecordingSoundPairing.AirGlint, RecordingSoundMoment.Start, previewCts.Token));
        Assert.True(player.PlayPreview(RecordingSoundPairing.DustMote, RecordingSoundMoment.Start, canceledPreviewCts.Token));
        canceledPreviewCts.Cancel();
        Assert.False(player.PlayPreview(RecordingSoundPairing.DustMote, RecordingSoundMoment.Stop, canceledPreviewCts.Token));
        Assert.True(player.Play(RecordingSoundPairing.MutedConfirm, RecordingSoundMoment.Stop));

        releaseFirstStop.TrySetResult(true);
        await sentinelCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(failures);
        Assert.Equal(4, Volatile.Read(ref invocationCount));
    }

    private static XElement FindNamedElement(XDocument document, string name)
    {
        var element = document.Descendants()
            .FirstOrDefault(node => (string?)node.Attribute(XName.Get("Name", XamlNamespace)) == name);
        Assert.True(element is not null, $"Expected XAML element '{name}'.");
        return element!;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
