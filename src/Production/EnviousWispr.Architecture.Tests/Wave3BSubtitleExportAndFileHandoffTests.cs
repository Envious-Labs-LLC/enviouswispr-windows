using System.Text;
using System.Xml.Linq;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Lifecycle;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave3BSubtitleExportAndFileHandoffTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"EnviousWisprWave3B-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SrtAndVttFormatsSerializeTimestampsEscapingAndUtf8WithoutBom()
    {
        var raw = "Read A & B <tag> {bold} a --> b now.";
        var spans = new[]
        {
            new TranscriptTimingSpan(0, 4, 0, 1250, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(5, 6, 1260, 1400, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(7, 8, 1400, 1500, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(9, 10, 1500, 1600, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(11, 16, 1600, 1800, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(17, 23, 1800, 2000, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(24, 25, 2000, 2100, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(26, 29, 2100, 2250, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(30, 31, 2250, 2350, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(32, 36, 2350, 2600, TranscriptTimingProvenance.Word),
        };
        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            3000,
            spans);

        var srtOutcome = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.True(srtOutcome.Succeeded);
        var srt = srtOutcome.Value!;
        Assert.Contains("00:00:00,000 --> 00:00:02,600", srt.Text, StringComparison.Ordinal);
        Assert.Contains("- ->", srt.Text, StringComparison.Ordinal);
        Assert.Contains("<\u200Btag>", srt.Text, StringComparison.Ordinal);
        Assert.Contains("{\u200Bbold}", srt.Text, StringComparison.Ordinal);
        Assert.False(srt.Bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));

        var vttOutcome = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Vtt);
        Assert.True(vttOutcome.Succeeded);
        var vtt = vttOutcome.Value!;
        Assert.StartsWith("WEBVTT\n\n1\n", vtt.Text, StringComparison.Ordinal);
        Assert.Contains("00:00:00.000 --> 00:00:02.600", vtt.Text, StringComparison.Ordinal);
        Assert.Contains("A &amp; B &lt;tag&gt;", vtt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CueSegmentationSplitsPausesCapsDurationExtendsShortCuesAndWrapsLines()
    {
        var raw = "One two three four five six seven eight nine ten. Pause later word.";
        var spans = new List<TranscriptTimingSpan>();
        var words = new[] { "One", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten.", "Pause", "later", "word." };
        var cursor = 0;
        var ms = 0;
        for (var i = 0; i < words.Length; i++)
        {
            var idx = raw.IndexOf(words[i], cursor, StringComparison.Ordinal);
            if (words[i] == "Pause")
            {
                ms += 900;
            }

            var start = ms;
            var end = start + 800;
            spans.Add(new TranscriptTimingSpan(idx, idx + words[i].Length, start, end, TranscriptTimingProvenance.Word));
            cursor = idx + words[i].Length;
            ms = end + 20;
        }

        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            20_000,
            spans);

        var exported = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.True(exported.Succeeded);
        var cues = exported.Value!.Cues;
        Assert.True(cues.Count >= 2);
        for (var i = 0; i < cues.Count; i++)
        {
            Assert.True(cues[i].EndMs > cues[i].StartMs);
            Assert.True(cues[i].EndMs - cues[i].StartMs <= SubtitleExporter.PreferredMaxCueDurationMs);
            Assert.True(cues[i].Lines.Count <= SubtitleExporter.MaxLinesPerCue);
            foreach (var line in cues[i].Lines)
            {
                Assert.True(line.Length <= SubtitleExporter.MaxLineGraphemes);
            }

            if (i + 1 < cues.Count)
            {
                Assert.True(cues[i].EndMs <= cues[i + 1].StartMs);
            }
        }
    }

    [Fact]
    public void CjkWrappingRespectsMax20GraphemesAndNoLineStartPunctuation()
    {
        var raw = "今天天气真好我们一起去公园散步然后吃饭。";
        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            4000,
            [new TranscriptTimingSpan(0, raw.Length, 0, 3500, TranscriptTimingProvenance.Segment)]);

        var exported = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Vtt);
        Assert.True(exported.Succeeded);
        foreach (var cue in exported.Value!.Cues)
        {
            Assert.True(cue.Lines.Count <= SubtitleExporter.MaxLinesPerCue);
            foreach (var line in cue.Lines)
            {
                Assert.True(line.Length <= SubtitleExporter.MaxCjkLineGraphemes);
                Assert.False(line.StartsWith('。'));
            }
        }
    }

    [Fact]
    public void SubtitleExporterRefusesMissingOrTamperedSidecarWithoutFabricatingTimestamps()
    {
        var raw = "Real speech text.";
        var missing = SubtitleExporter.Export(raw, null, null, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.False(missing.Succeeded);
        Assert.Equal(SubtitleUnavailableReason.MissingOrInvalidTiming, missing.FailureReason);

        var mismatched = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256("Different text."),
            2000,
            [new TranscriptTimingSpan(0, raw.Length, 0, 1500, TranscriptTimingProvenance.Segment)]);
        var wrongHash = SubtitleExporter.Export(raw, null, mismatched, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.False(wrongHash.Succeeded);
        Assert.Equal(SubtitleUnavailableReason.MissingOrInvalidTiming, wrongHash.FailureReason);

        var empty = SubtitleExporter.Export("   ", null, mismatched, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.False(empty.Succeeded);
        Assert.Equal(SubtitleUnavailableReason.EmptyTranscript, empty.FailureReason);
    }

    [Fact]
    public void MultiSpeakerLabelsPrefixCuesWhenEnabledAndRespectOmission()
    {
        var raw = "Hello there. Hi back.";
        var spans = new[]
        {
            new TranscriptTimingSpan(0, 5, 0, 500, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(6, 12, 500, 1000, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(13, 15, 2000, 2400, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(16, 21, 2400, 3000, TranscriptTimingProvenance.Word),
        };
        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            3500,
            spans);
        var speakers = new[]
        {
            new SubtitleSpeakerSegment(0, 12, "spk-1", "Alice"),
            new SubtitleSpeakerSegment(13, 21, "spk-2", "Bob"),
        };

        var caps = SubtitleExporter.GetImportCapabilities(raw, null, sidecar, SubtitleTextMode.Original, speakers: speakers);
        Assert.True(caps.CanExport);
        Assert.True(caps.HasMultipleSpeakers);

        var named = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Srt, includeSpeakerNames: true, speakers: speakers);
        Assert.True(named.Succeeded);
        Assert.True(named.Value!.IncludesSpeakerNames);
        Assert.Contains("Alice: Hello there.", named.Value.Text, StringComparison.Ordinal);
        Assert.Contains("Bob: Hi back.", named.Value.Text, StringComparison.Ordinal);

        var unnamed = SubtitleExporter.Export(raw, null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Srt, includeSpeakerNames: false, speakers: speakers);
        Assert.True(unnamed.Succeeded);
        Assert.False(unnamed.Value!.IncludesSpeakerNames);
        Assert.DoesNotContain("Alice:", unnamed.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanedProjectionAndRepolishedExportAlignThroughWordDiffAndKeepValidTiming()
    {
        var raw = "um hello brave world";
        var rawSpans = new[]
        {
            new TranscriptTimingSpan(0, 2, 100, 250, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(3, 8, 400, 900, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(9, 14, 950, 1300, TranscriptTimingProvenance.Word),
            new TranscriptTimingSpan(15, 20, 1350, 1800, TranscriptTimingProvenance.Word),
        };
        var rawSidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            2000,
            rawSpans);

        var cleaned = "Hello brave world.";
        var projected = SubtitleExporter.ProjectSidecarToCleanedText(rawSidecar, raw, cleaned);
        Assert.NotNull(projected);
        Assert.NotNull(projected!.ValidatedForText(cleaned));

        var repolished = "Hello, courageous world!";
        var exported = SubtitleExporter.Export(cleaned, repolished, projected, SubtitleTextMode.Cleaned, SubtitleFormat.Srt);
        Assert.True(exported.Succeeded);
        Assert.Contains("courageous world!", exported.Value!.Text, StringComparison.Ordinal);
        Assert.True(exported.Value.Cues[0].StartMs >= 350);
    }

    [Fact]
    public void TimingSidecarBuilderMergesSentencePieceSubwordsAndHandlesPieceFallbacks()
    {
        var rawText = "Hello understand. Next chunk here.";
        var pieces = new[]
        {
            new TimedTranscriptPiece(
                "Hello understand.",
                StartMs: 0,
                EndMs: 2500,
                ShiftedTokens:
                [
                    new TranscriptTokenTiming("\u2581Hello", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(600)),
                    new TranscriptTokenTiming("\u2581un", TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(850)),
                    new TranscriptTokenTiming("der", TimeSpan.FromMilliseconds(850), TimeSpan.FromMilliseconds(1050)),
                    new TranscriptTokenTiming("stand", TimeSpan.FromMilliseconds(1050), TimeSpan.FromMilliseconds(1400)),
                    new TranscriptTokenTiming(".", TimeSpan.FromMilliseconds(1400), TimeSpan.FromMilliseconds(1450)),
                ]),
            new TimedTranscriptPiece(
                "Next chunk here.",
                StartMs: 2500,
                EndMs: 5000,
                ShiftedTokens: null),
        };

        var sidecar = TranscriptTimingSidecarBuilder.Build(rawText, pieces, mediaEndMs: 5000);
        Assert.NotNull(sidecar);
        Assert.Equal(3, sidecar!.Spans.Count);
        Assert.Equal(TranscriptTimingProvenance.Word, sidecar.Spans[0].Provenance);
        Assert.Equal("understand.", rawText[sidecar.Spans[1].Utf16Start..sidecar.Spans[1].Utf16End]);
        Assert.Equal(700, sidecar.Spans[1].StartMs);
        Assert.Equal(1450, sidecar.Spans[1].EndMs);
        Assert.Equal(TranscriptTimingProvenance.Segment, sidecar.Spans[2].Provenance);
        Assert.Equal(2500, sidecar.Spans[2].StartMs);
        Assert.Equal(5000, sidecar.Spans[2].EndMs);
    }

    [Fact]
    public void SuggestDefaultStemStripsRepeatedMediaAndSubtitleExtensions()
    {
        Assert.Equal("interview", SubtitleExporter.SuggestDefaultStem("interview.wav"));
        Assert.Equal("board meeting", SubtitleExporter.SuggestDefaultStem("board meeting.mp4.srt"));
        Assert.Equal("voice memo", SubtitleExporter.SuggestDefaultStem("voice memo.m4a"));
        Assert.Equal("custom", SubtitleExporter.SuggestDefaultStem("   ", fallback: "custom"));
    }

    /// <summary>A long word whose end was measured keeps it; an estimated one is still shortened. Ref: #547.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAnEstimatedWordEndIsShortenedByExport(bool measured)
    {
        const string raw = "Langsamkeit jetzt";
        var sidecar = TranscriptTimingSidecarBuilder.Build(
            raw,
            [
                new TimedTranscriptPiece(raw, StartMs: 0, EndMs: 2500, ShiftedTokens:
                [
                    new TranscriptTokenTiming("Langsamkeit", TimeSpan.Zero, TimeSpan.FromSeconds(2), measured),
                    new TranscriptTokenTiming("jetzt", TimeSpan.FromMilliseconds(2050), TimeSpan.FromMilliseconds(2400), measured),
                ]),
            ],
            mediaEndMs: 2500);

        var outcome = SubtitleExporter.Export(raw, null, sidecar!, SubtitleTextMode.Original, SubtitleFormat.Srt);

        Assert.True(outcome.Succeeded);
        // Both words make one cue only while the first keeps its two seconds.
        Assert.Equal(measured, outcome.Value!.Text.Contains("00:00:00,000 --> 00:00:02,400", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiPieceFileTranscriptionOffsetsTimingsAndRetainsSidecarOnCancel()
    {
        var silenceAndTone = new float[(int)(55 * AudioPieceCutter.SampleRate) + (int)(0.5 * AudioPieceCutter.SampleRate) + (int)(20 * AudioPieceCutter.SampleRate)];
        Array.Fill(silenceAndTone, 0.3f, 0, (int)(55 * AudioPieceCutter.SampleRate));
        Array.Fill(silenceAndTone, 0.3f, (int)(55.5 * AudioPieceCutter.SampleRate), (int)(20 * AudioPieceCutter.SampleRate));

        var pieceIndex = 0;
        var source = new SampleArraySource(silenceAndTone, AudioPieceCutter.SampleRate);
        var result = await FileTranscriptionJob.RunAsync(
            source,
            new FileTranscriptionEnvironment(
                (audio, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    pieceIndex++;
                    var text = pieceIndex == 1 ? "First piece words" : "Second piece words";
                    return Task.FromResult(new Transcript(
                        audio.SessionId,
                        text,
                        "parakeet-v3",
                        [
                            new TranscriptTokenTiming("\u2581" + (pieceIndex == 1 ? "First" : "Second"), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),
                            new TranscriptTokenTiming("\u2581piece", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)),
                            new TranscriptTokenTiming("\u2581words", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)),
                        ]));
                },
                (transcript, _) => Task.FromResult(transcript.Text + ".")),
            progress: null,
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Equal("First piece words Second piece words.", result.Text);
        Assert.NotNull(result.TimingSidecar);
        Assert.NotNull(result.TimingSidecar!.ValidatedForText(result.Text));
        Assert.True(result.TimingSidecar.Spans[^1].StartMs >= 50_000);

        using var cts = new CancellationTokenSource();
        var cancelPiece = 0;
        var cancelledResult = await FileTranscriptionJob.RunAsync(
            new SampleArraySource(silenceAndTone, AudioPieceCutter.SampleRate),
            new FileTranscriptionEnvironment(
                (audio, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    cancelPiece++;
                    if (cancelPiece == 2)
                    {
                        cts.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }

                    return Task.FromResult(new Transcript(
                        audio.SessionId,
                        "Partial words",
                        "whisper",
                        [new TranscriptTokenTiming("Partial", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(800))]));
                },
                (transcript, _) => Task.FromResult(transcript.Text)),
            progress: null,
            cts.Token);

        Assert.Equal(FileTranscriptionOutcome.Cancelled, cancelledResult.Outcome);
        Assert.NotNull(cancelledResult.TimingSidecar);
        Assert.NotNull(cancelledResult.TimingSidecar!.ValidatedForText(cancelledResult.Text));
    }

    [Fact]
    public async Task TimingSidecarsPersistLoadAndCleanUpOnDeletePruneAndClear()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "history.db");
        var jsonPath = Path.Combine(_tempDir, "history.json");
        var timingsDir = Path.Combine(_tempDir, "transcripts", ".timings");
        var timingStore = new TranscriptTimingStore(timingsDir);

        using var sqliteStore = new SqliteHistoryStore(dbPath, jsonPath, Path.Combine(_tempDir, "rec"), timingsDir);
        var recoveryStore = new NullRecoveryTextStore();
        var persistence = new SessionPersistence(
            recoveryStore,
            sqliteStore,
            NullAppLogger.Instance,
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects());

        var text1 = "Transcript one words.";
        var sidecar1 = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            text1,
            [new TranscriptTokenTiming("Transcript one words.", TimeSpan.Zero, TimeSpan.FromSeconds(2))],
            2000)!;
        var savedId1 = await persistence.SaveHistoryAsync(
            new Transcript(DictationSessionId.Create(), text1, "parakeet"),
            text1,
            HistoryWriteIntent.FileTranscription(),
            HistorySnippetMask.None,
            sourceFilePath: Path.Combine(_tempDir, "one.wav"),
            timingSidecar: sidecar1);

        Assert.NotNull(savedId1);
        Assert.True(timingStore.HasSidecar(savedId1!.Value));
        Assert.NotNull(await timingStore.LoadAsync(savedId1.Value, text1));
        Assert.Null(await timingStore.LoadAsync(savedId1.Value, "Modified text"));

        await sqliteStore.DeleteAsync(savedId1.Value);
        Assert.False(timingStore.HasSidecar(savedId1.Value));

        var id2 = await persistence.SaveHistoryAsync(
            new Transcript(DictationSessionId.Create(), text1, "parakeet"),
            text1,
            HistoryWriteIntent.FileTranscription(),
            HistorySnippetMask.None,
            timingSidecar: sidecar1);
        Assert.NotNull(id2);
        Assert.True(timingStore.HasSidecar(id2!.Value));

        await sqliteStore.ClearAsync();
        Assert.False(timingStore.HasSidecar(id2.Value));

        using var legacyJsonStore = new JsonHistoryStore(
            Path.Combine(_tempDir, "legacy.json"),
            Path.Combine(_tempDir, "legacy-rec"),
            timingsDir);
        var oldEntry = DictationHistoryEntry.Create(DateTimeOffset.UtcNow.AddDays(-60), text1, "parakeet", wasPolished: false, wasDelivered: true);
        await legacyJsonStore.AddAsync(oldEntry, retentionDays: 90, DateTimeOffset.UtcNow);
        await timingStore.SaveAsync(oldEntry.Id, sidecar1);
        Assert.True(timingStore.HasSidecar(oldEntry.Id));

        await legacyJsonStore.LoadAsync(retentionDays: 7, DateTimeOffset.UtcNow);
        Assert.False(timingStore.HasSidecar(oldEntry.Id));
    }

    [Fact]
    public async Task StagedTextExportGuardsAgainstDestinationChangeAndCleansPlaceholders()
    {
        Directory.CreateDirectory(_tempDir);
        var target = Path.Combine(_tempDir, "export.srt");
        File.WriteAllText(target, "original content");
        var initialStamp = ExportFileStamp.Capture(target);

        var raced = await StagedTextExportWorkflow.WriteStagedBytesAsync(
            target,
            initialStamp,
            Encoding.UTF8.GetBytes("new subtitle"),
            cleanupEmptyPlaceholderOnFailure: true,
            new HistoryAudioExportHooks(BeforePublishAsync: () =>
            {
                File.WriteAllText(target, "external edit happened!");
                return Task.CompletedTask;
            }));

        Assert.Equal(HistoryAudioExportOutcome.DestinationChangedDuringExport, raced.Outcome);
        Assert.Equal("external edit happened!", File.ReadAllText(target));

        var fresh = Path.Combine(_tempDir, "placeholder.vtt");
        File.WriteAllBytes(fresh, []);
        var emptyStamp = ExportFileStamp.Capture(fresh);
        var writeResult = await StagedTextExportWorkflow.WriteStagedBytesAsync(
            fresh,
            emptyStamp,
            Encoding.UTF8.GetBytes("WEBVTT\n\n1\n00:00:00.000 --> 00:00:01.000\nHi\n"));
        Assert.Equal(HistoryAudioExportOutcome.Succeeded, writeResult.Outcome);
        Assert.Contains("WEBVTT", File.ReadAllText(fresh), StringComparison.Ordinal);
    }

    [Fact]
    public void MediaFileHandoffPolicyExtractsArgumentsAndValidatesExtensionsAndDirectories()
    {
        Directory.CreateDirectory(_tempDir);
        var wavFile = Path.Combine(_tempDir, "clip.wav");
        var mp4File = Path.Combine(_tempDir, "video.mp4");
        var badFile = Path.Combine(_tempDir, "notes.pdf");
        File.WriteAllText(wavFile, "dummy");
        File.WriteAllText(mp4File, "dummy");
        File.WriteAllText(badFile, "dummy");

        Assert.Null(MediaFileHandoffPolicy.ExtractLaunchTarget([]));
        Assert.Null(MediaFileHandoffPolicy.ExtractLaunchTarget(["--autostart", "/Embedding"]));
        Assert.Equal(mp4File, MediaFileHandoffPolicy.ExtractLaunchTarget(["--autostart", $"\"{mp4File}\""]));
        Assert.Equal(wavFile, MediaFileHandoffPolicy.ExtractLaunchTarget(["--transcribe-file", wavFile]));
        Assert.Equal(wavFile, MediaFileHandoffPolicy.ExtractLaunchTarget([$"--transcribe-file={wavFile}"]));
        Assert.Equal(wavFile, MediaFileHandoffPolicy.ExtractLaunchTarget(["--", wavFile]));

        var resolvedRelative = MediaFileHandoffPolicy.ExtractLaunchTarget(["relative.mp4"], p => Path.Combine(_tempDir, p));
        Assert.Equal(Path.Combine(_tempDir, "relative.mp4"), resolvedRelative);

        var fileUri = new Uri(mp4File).AbsoluteUri;
        Assert.Equal(mp4File, MediaFileHandoffPolicy.ExtractLaunchTarget([fileUri]));

        Assert.True(MediaFileHandoffPolicy.ValidateIncomingFilePath(wavFile).IsValid);
        Assert.True(MediaFileHandoffPolicy.ValidateIncomingFilePath(mp4File).IsValid);
        Assert.Equal(MediaHandoffValidationStatus.IsDirectory, MediaFileHandoffPolicy.ValidateIncomingFilePath(_tempDir).Status);
        Assert.Equal(MediaHandoffValidationStatus.Missing, MediaFileHandoffPolicy.ValidateIncomingFilePath(Path.Combine(_tempDir, "ghost.mp3")).Status);
        Assert.Equal(MediaHandoffValidationStatus.UnsupportedExtension, MediaFileHandoffPolicy.ValidateIncomingFilePath(badFile).Status);
        Assert.Equal(MediaHandoffValidationStatus.InvalidPath, MediaFileHandoffPolicy.ValidateIncomingFilePath("bad\0path.wav").Status);
    }

    [Fact]
    public async Task SingleInstanceChannelPreservesEmptyActivationAndForwardsFilePathWithForegroundGrant()
    {
        var key = $"EnviousLabs.EnviousWispr.Wave3BTests.{Guid.NewGuid():N}";
        await using var channel = new SingleInstanceActivationChannel(key);

        var legacyActivated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedFiles = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ActivationRequested += (_, _) => legacyActivated.TrySetResult();
        channel.ActivationReceived += (_, e) =>
        {
            if (e.FilePath is not null)
            {
                receivedFiles.TrySetResult(e.FilePath);
            }
        };
        channel.Start();

        Assert.True(await SingleInstanceActivationChannel.RequestActivationAsync(key, TimeSpan.FromSeconds(2)));
        await legacyActivated.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var sequence = new List<string>();
        var targetFile = @"C:\Temp\Videos\sample recording.mp4";
        Assert.True(await SingleInstanceActivationChannel.RequestActivationAsync(
            key,
            TimeSpan.FromSeconds(2),
            targetFile,
            allowSetForegroundWindow: _ => sequence.Add("foreground-granted")));

        var deliveredPath = await receivedFiles.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(targetFile, deliveredPath);
        Assert.Equal(["foreground-granted"], sequence);
    }

    [Fact]
    public void AppAndXamlContractsExposeWave3BSubtitleExportAndStagedFileHandoffControls()
    {
        var root = FindRepositoryRoot();
        var appDir = AppXamlSources.AppDirectory(root);

        var programCs = File.ReadAllText(Path.Combine(appDir, "Program.cs"));
        Assert.Contains("public static void Main(string[] args)", programCs, StringComparison.Ordinal);
        Assert.Contains("MediaFileHandoffPolicy.ExtractLaunchTarget(args)", programCs, StringComparison.Ordinal);

        var contractsCs = File.ReadAllText(Path.Combine(appDir, "Contracts", "MainWindowHostContracts.cs"));
        var binderCs = File.ReadAllText(Path.Combine(appDir, "Contracts", "MainWindowHostBinder.cs"));
        Assert.Contains("ITranscriptTimingStore? TranscriptTimingStore", contractsCs, StringComparison.Ordinal);
        Assert.Contains("_window.TranscriptTimingStore = _history.TranscriptTimingStore;", binderCs, StringComparison.Ordinal);
        Assert.Contains("_window.TranscriptTimingStore = null;", binderCs, StringComparison.Ordinal);

        var mainDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var xamlNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        XElement? FindByName(string name) => mainDoc.Descendants().SingleOrDefault(e => (string?)e.Attribute(xamlNs + "Name") == name);

        // The file page offers both subtitle kinds, and every way a file comes in goes through the one discard check.
        Assert.NotNull(FindByName("TranscribeFilePage"));
        var done = File.ReadAllText(Path.Combine(appDir, "MainWindow.TranscribeFileDone.cs"));
        Assert.Contains("SaveSubtitlesRequested += async format => await ExportCurrentTranscribeFileSubtitlesAsync(format)", done, StringComparison.Ordinal);
        var page = File.ReadAllText(Path.Combine(appDir, "MainWindow.TranscribeFile.cs"));
        Assert.Contains("ReplaceFileAsync(check.ResolvedPath, FileImportJourneySource.Incoming)", page, StringComparison.Ordinal);
        Assert.Contains("ReplaceFileAsync(file.Path, FileImportJourneySource.File)", page, StringComparison.Ordinal);

        var historyTemplate = FindByName("HistoryList")!
            .Descendants(XName.Get("DataTemplate", "http://schemas.microsoft.com/winfx/2006/xaml/presentation"))
            .Last()
            .ToString();
        Assert.Contains("Export subtitles", historyTemplate, StringComparison.Ordinal);
        Assert.Contains("CardExportSrtMenuItem_Click", historyTemplate, StringComparison.Ordinal);
        Assert.Contains("CardExportVttMenuItem_Click", historyTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFromTokenTimingsPreservesIndividualSpaceFreeScriptTokenBoundaries()
    {
        var raw = "\u4ECA\u65E5\u306F\u826F\u3044\u5929\u6C17\u3067\u3059\u3002";
        var sidecar = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            raw,
            [
                new TranscriptTokenTiming("\u4ECA\u65E5\u306F", TimeSpan.Zero, TimeSpan.FromMilliseconds(800)),
                new TranscriptTokenTiming("\u826F\u3044", TimeSpan.FromMilliseconds(800), TimeSpan.FromMilliseconds(1600)),
                new TranscriptTokenTiming("\u5929\u6C17", TimeSpan.FromMilliseconds(1600), TimeSpan.FromMilliseconds(2400)),
                new TranscriptTokenTiming("\u3067\u3059", TimeSpan.FromMilliseconds(2400), TimeSpan.FromMilliseconds(3200)),
                new TranscriptTokenTiming("\u3002", TimeSpan.FromMilliseconds(3200), TimeSpan.FromMilliseconds(3400)),
            ],
            3400);

        Assert.NotNull(sidecar);
        Assert.NotNull(sidecar!.ValidatedForText(raw));
        Assert.Equal(4, sidecar.Spans.Count);
        Assert.Equal("\u4ECA\u65E5\u306F", raw[sidecar.Spans[0].Utf16Start..sidecar.Spans[0].Utf16End]);
        Assert.Equal("\u826F\u3044", raw[sidecar.Spans[1].Utf16Start..sidecar.Spans[1].Utf16End]);
        Assert.Equal("\u5929\u6C17", raw[sidecar.Spans[2].Utf16Start..sidecar.Spans[2].Utf16End]);
        Assert.Equal("\u3067\u3059\u3002", raw[sidecar.Spans[3].Utf16Start..sidecar.Spans[3].Utf16End]);
        Assert.Equal(800, sidecar.Spans[1].StartMs);
        Assert.Equal(1600, sidecar.Spans[2].StartMs);
        Assert.Equal(2400, sidecar.Spans[3].StartMs);
    }

    [Fact]
    public void LargeTranscriptAlignmentDoesNotMisalignRepeatedCommonWords()
    {
        var rawWords = new List<string>(420);
        for (var i = 0; i < 10; i++)
        {
            rawWords.Add($"lead{i:D3}");
        }

        rawWords.Add("the");
        for (var i = 11; i < 60; i++)
        {
            rawWords.Add($"filler{i:D3}");
        }

        rawWords.Add("the");
        rawWords.Add("targetword");
        for (var i = 62; i < 420; i++)
        {
            rawWords.Add($"tail{i:D3}");
        }

        var rawBuilder = new StringBuilder();
        var spans = new List<TranscriptTimingSpan>(rawWords.Count);
        for (var i = 0; i < rawWords.Count; i++)
        {
            if (i > 0)
            {
                rawBuilder.Append(' ');
            }

            var startOffset = rawBuilder.Length;
            rawBuilder.Append(rawWords[i]);
            spans.Add(new TranscriptTimingSpan(
                startOffset,
                rawBuilder.Length,
                i * 1000,
                (i * 1000) + 800,
                TranscriptTimingProvenance.Word));
        }

        var cleanWords = new List<string>(370);
        for (var i = 0; i < 10; i++)
        {
            cleanWords.Add($"lead{i:D3}");
        }

        cleanWords.Add("the");
        cleanWords.Add("targetword");
        for (var i = 62; i < 420; i++)
        {
            cleanWords.Add($"tail{i:D3}");
        }

        var rawText = rawBuilder.ToString();
        var cleanedText = string.Join(' ', cleanWords);
        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(rawText),
            420_000,
            spans);

        var exported = SubtitleExporter.Export(
            rawText,
            cleanedText,
            sidecar,
            SubtitleTextMode.Cleaned,
            SubtitleFormat.Srt);

        Assert.True(exported.Succeeded);
        Assert.NotNull(exported.Value);
        var targetCue = exported.Value!.Cues.Single(
            cue => cue.Lines.Any(line => line.Contains("targetword", StringComparison.Ordinal)));
        Assert.True(targetCue.StartMs >= 60_000, $"Expected cue to align to 'the targetword' at >= 60000ms, got {targetCue.StartMs}ms.");
    }

    [Fact]
    public async Task AtomicTimingSidecarPersistenceLeavesNoOrphansDuringConcurrentClearAndImmediatePrune()
    {
        Directory.CreateDirectory(_tempDir);
        var sqliteDb = Path.Combine(_tempDir, "concurrent.db");
        var sqliteTimings = Path.Combine(_tempDir, "sqlite-timings");
        var sqliteTimingStore = new TranscriptTimingStore(sqliteTimings);
        using var sqliteStore = new SqliteHistoryStore(
            sqliteDb,
            recordingsDirectory: Path.Combine(_tempDir, "sqlite-rec"),
            timingsDirectory: sqliteTimings);

        var now = DateTimeOffset.UtcNow;
        var text = "Concurrent timing words.";
        var sidecar = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            text,
            [new TranscriptTokenTiming("Concurrent timing words.", TimeSpan.Zero, TimeSpan.FromSeconds(1))],
            1000)!;

        var expiredEntry = DictationHistoryEntry.Create(now.AddDays(-30), text, "parakeet", wasPolished: false, wasDelivered: true);
        var expiredAdd = await sqliteStore.AddAsync(expiredEntry, retentionDays: 7, now, sidecar);
        Assert.True(expiredAdd.Succeeded);
        Assert.False(sqliteTimingStore.HasSidecar(expiredEntry.Id));

        var addTasks = Enumerable.Range(0, 12).Select(async i =>
        {
            var entry = DictationHistoryEntry.Create(now.AddSeconds(i), text, "parakeet", wasPolished: false, wasDelivered: true);
            await sqliteStore.AddAsync(entry, retentionDays: 90, now, sidecar);
        });
        var clearTasks = Enumerable.Range(0, 4).Select(_ => sqliteStore.ClearAsync());
        await Task.WhenAll(addTasks.Concat(clearTasks));
        Assert.True((await sqliteStore.ClearAsync()).Succeeded);
        Assert.Empty(Directory.EnumerateFiles(sqliteTimings, "*.json"));

        var jsonPath = Path.Combine(_tempDir, "concurrent.json");
        var jsonTimings = Path.Combine(_tempDir, "json-timings");
        var jsonTimingStore = new TranscriptTimingStore(jsonTimings);
        using var jsonStore = new JsonHistoryStore(jsonPath, Path.Combine(_tempDir, "json-rec"), jsonTimings);

        var expiredJson = DictationHistoryEntry.Create(now.AddDays(-30), text, "parakeet", wasPolished: false, wasDelivered: true);
        Assert.True((await jsonStore.AddAsync(expiredJson, retentionDays: 7, now, sidecar)).Succeeded);
        Assert.False(jsonTimingStore.HasSidecar(expiredJson.Id));

        var liveJson = DictationHistoryEntry.Create(now, text, "parakeet", wasPolished: false, wasDelivered: true);
        Assert.True((await jsonStore.AddAsync(liveJson, retentionDays: 90, now, sidecar)).Succeeded);
        Assert.True(jsonTimingStore.HasSidecar(liveJson.Id));
        Assert.True((await jsonStore.ClearAsync()).Succeeded);
        Assert.False(jsonTimingStore.HasSidecar(liveJson.Id));
    }

    [Fact]
    public void CleanedMultiSentenceJapaneseTranscriptPreservesUneditedSentenceTiming()
    {
        var raw = "\u4ECA\u65E5\u306F\u826F\u3044\u5929\u6C17\u3067\u3059\u3002\u660E\u65E5\u306F\u96E8\u3067\u3059\u3002";
        var cleaned = "\u4ECA\u65E5\u306F\u3068\u3066\u3082\u826F\u3044\u5929\u6C17\u3067\u3059\u3002\u660E\u65E5\u306F\u96E8\u3067\u3059\u3002";
        var sidecar = new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(raw),
            12_000,
            [
                new TranscriptTimingSpan(0, 3, 0, 800, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(3, 5, 800, 1500, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(5, 7, 1500, 2200, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(7, 10, 2200, 3000, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(10, 13, 10_000, 10_700, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(13, 14, 10_700, 11_100, TranscriptTimingProvenance.Word),
                new TranscriptTimingSpan(14, 17, 11_100, 12_000, TranscriptTimingProvenance.Word),
            ]);

        var exported = SubtitleExporter.Export(raw, cleaned, sidecar, SubtitleTextMode.Cleaned, SubtitleFormat.Srt);
        Assert.True(exported.Succeeded);
        Assert.NotNull(exported.Value);
        Assert.Equal(2, exported.Value!.Cues.Count);
        var secondCue = exported.Value.Cues[1];
        Assert.Contains("\u660E\u65E5\u306F\u96E8\u3067\u3059\u3002", string.Concat(secondCue.Lines), StringComparison.Ordinal);
        Assert.True(secondCue.StartMs >= 9900, $"Expected second sentence cue to stay anchored near 10000ms, got {secondCue.StartMs}ms.");
    }

    [Fact]
    public void SegmentOnlyWhisperTimingPreservesSegmentSpanAndCueDurations()
    {
        var raw = "Alpha bravo charlie delta echo foxtrot golf hotel india juliet kilo lima mike november oscar papa quebec romeo sierra tango.";
        var sidecar = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            raw,
            [new TranscriptTokenTiming(raw, TimeSpan.Zero, TimeSpan.FromSeconds(6))],
            6000);

        Assert.NotNull(sidecar);
        var span = Assert.Single(sidecar!.Spans);
        Assert.Equal(TranscriptTimingProvenance.Segment, span.Provenance);
        Assert.Equal(0, span.Utf16Start);
        Assert.Equal(raw.Length, span.Utf16End);

        var exported = SubtitleExporter.Export(raw, cleanedText: null, sidecar, SubtitleTextMode.Original, SubtitleFormat.Srt);
        Assert.True(exported.Succeeded);
        Assert.NotNull(exported.Value);
        Assert.True(exported.Value!.Cues.Count >= 2);
        Assert.All(exported.Value.Cues, cue => Assert.True(cue.EndMs - cue.StartMs >= 500));
    }

    [Fact]
    public async Task LockedTimingSidecarPreventsCleanClearAndRetriesPendingDeletes()
    {
        Directory.CreateDirectory(_tempDir);
        var sqliteDb = Path.Combine(_tempDir, "locked.db");
        var sqliteTimings = Path.Combine(_tempDir, "locked-timings");
        var timingStore = new TranscriptTimingStore(sqliteTimings);
        using var sqliteStore = new SqliteHistoryStore(
            sqliteDb,
            recordingsDirectory: Path.Combine(_tempDir, "locked-rec"),
            timingsDirectory: sqliteTimings);

        var now = DateTimeOffset.UtcNow;
        var text = "Locked timing entry.";
        var sidecar = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            text,
            [new TranscriptTokenTiming(text, TimeSpan.Zero, TimeSpan.FromSeconds(2))],
            2000)!;
        var entry = DictationHistoryEntry.Create(now, text, "parakeet", wasPolished: false, wasDelivered: true);
        Assert.True((await sqliteStore.AddAsync(entry, retentionDays: 90, now, sidecar)).Succeeded);

        var sidecarPath = Path.Combine(sqliteTimings, $"{entry.Id:D}.json");
        Assert.True(File.Exists(sidecarPath));

        if (OperatingSystem.IsWindows())
        {
            using (var lockStream = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var blockedClear = await sqliteStore.ClearAsync();
                Assert.False(blockedClear.Succeeded);
                Assert.True(File.Exists(sidecarPath));
                Assert.NotNull(await sqliteStore.GetAsync(entry.Id));

                timingStore.Delete(entry.Id);
                Assert.True(File.Exists(sidecarPath));
            }

            _ = await sqliteStore.LoadAsync(90, now);
            Assert.False(File.Exists(sidecarPath));
            Assert.True((await sqliteStore.ClearAsync()).Succeeded);
            Assert.Empty(Directory.EnumerateFiles(sqliteTimings, "*.json"));
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Production", "EnviousWispr.App", "MainWindow.xaml")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class SampleArraySource(float[] samples, int sampleRate) : IAudioSampleSource
    {
        private int _pos;

        public TimeSpan? Duration { get; } = TimeSpan.FromSeconds(samples.Length / (double)sampleRate);

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, samples.Length - _pos);
            samples.AsSpan(_pos, count).CopyTo(buffer);
            _pos += count;
            return count;
        }
    }

    private sealed class NullAppLogger : IAppLogger
    {
        public static NullAppLogger Instance { get; } = new();

        public void Write(AppLogEntry entry)
        {
        }
    }

    private sealed class NullRecoveryTextStore : IRecoveryTextStore
    {
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing));

        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class NullPersistenceEffects : ISessionPersistenceEffects
    {
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered)
        {
        }

        public void ClearRecoveredText()
        {
        }

        public void NotifyHistoryChanged()
        {
        }
    }
}
