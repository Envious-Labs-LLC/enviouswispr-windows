using System.IO.Compression;
using System.Text.Json;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Reliability;
using EnviousWispr.Services.UserData;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A test here changes the app's language, which every test in the process shares, so it runs alone.</summary>
[CollectionDefinition("AppLanguage", DisableParallelization = true)]
public sealed class AppLanguageRunsAlone;

[Collection("AppLanguage")]
public sealed class SpeakerLanguageTests
{
    private const string Heard = "hello there\n\nhi to you..";

    private static readonly SpeakerTurn[] Turns =
    [
        new(1, 0, 11, 0, 2_000, "Hello there."),
        new(SpeakerTurn.Both, 13, 24, 2_000, 4_000, "Hi to you."),
    ];

    [Fact]
    public async Task InGermanThePageAndItsFilesNameSpeakersInGermanAndTheDataExportStaysEnglish()
    {
        var labels = new SpeakerLabels(TranscriptTimingSidecar.ComputeTextSha256(Heard), Turns, new Dictionary<int, string>());

        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory, "history.db"));
            var entry = DictationHistoryEntry.Create(
                DateTimeOffset.UtcNow, SpeakerLabels.Join(Turns), "parakeet", false, false, originalText: Heard, languageCode: "en")
                with { Speakers = labels, SourceFilePath = @"C:\recordings\standup.wav" };
            Assert.True((await store.AddAsync(entry, 30, DateTimeOffset.UtcNow)).Succeeded);
            using var recovery = new WindowsRecoveryTextStore(Path.Combine(directory, "recovery.dat"));
            var destination = Path.Combine(directory, "my-data.zip");
            Loc.Use("de");
            try
            {
                Assert.Equal(["Sprecher 1", "Beide"], SpeakerTranscriptPresentation.Rows(labels, Heard).Select(row => row.Name));
                Assert.StartsWith("Sprecher 1 (0:00)\n", SpeakerTranscriptPresentation.Document(labels, Heard), StringComparison.Ordinal);
                Assert.Equal(["Sprecher 1", "Beide"], SpeakerSubtitles.Segments(labels, cleaned: true).Select(segment => segment.SpeakerName));
                Assert.Equal("Sprecher 1", Assert.Single(SpeakerTranscriptPresentation.People(labels)).DefaultName);

                Assert.True((await UserDataExportService.ExportAsync(
                    JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile(),
                    store, 30, recovery, destination, DateTimeOffset.UtcNow)).Succeeded);
            }
            finally
            {
                Loc.Use("en");
            }

            using var archive = ZipFile.OpenRead(destination);
            using var json = JsonDocument.Parse(archive.GetEntry(UserDataExportService.HistoryEntryName)!.Open());
            var turns = json.RootElement.GetProperty("entries")[0].GetProperty("turns").EnumerateArray();
            Assert.Equal(["Speaker 1", "Both"], turns.Select(turn => turn.GetProperty("speaker").GetString()));
        });
    }
}
