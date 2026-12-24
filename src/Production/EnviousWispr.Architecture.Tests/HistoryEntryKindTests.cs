using EnviousWispr.Core.History;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

public sealed class HistoryEntryKindTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static DictationHistoryEntry Entry(string engineId, string? sourceFilePath = null) =>
        new(Guid.NewGuid(), Now, "Some words", engineId, WasPolished: false, WasDelivered: true,
            SourceFilePath: sourceFilePath);

    [Theory]
    [InlineData("cohere-transcribe-large:vulkan")]
    [InlineData("cohere-transcribe-small:cpu")]
    public async Task ACohereDictationIsADictationInTheListTheFilterAndTheStore(string engineId)
    {
        var dictation = Entry(engineId);
        var file = Entry(engineId, @"C:\clips\call.wav");
        Assert.False(HistoryPresenter.IsFileTranscription(dictation));
        Assert.True(HistoryPresenter.IsFileTranscription(file));

        var directory = Directory.CreateTempSubdirectory("ew-history-kind");
        try
        {
            using var store = new SqliteHistoryStore(Path.Combine(directory.FullName, "history.db"));
            await store.AddAsync(dictation, 30, Now);
            await store.AddAsync(file, 30, Now);

            Assert.Equal(
                [dictation.Id],
                await store.QueryMatchingIdsAsync(new HistoryPageQuery(30, Now, 0, "", HistoryEntryKindFilter.Dictation)));
            Assert.Equal(
                [file.Id],
                await store.QueryMatchingIdsAsync(new HistoryPageQuery(30, Now, 0, "", HistoryEntryKindFilter.TranscribeFile)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
