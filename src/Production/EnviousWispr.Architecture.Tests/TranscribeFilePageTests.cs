using System.Reflection;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What the Transcribe a File page remembers on this PC, and what it counts. Ref: #924.</summary>
public sealed class TranscribeFilePageTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ew-file-page-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AMeasuredPaceIsStillThereAfterARestartAndGivesTheNextEstimate()
    {
        var measured = new FilePaceSample(
            FinalAsrEngine.Whisper, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4));
        Open().Remember(measured);

        // A run without AI polish does not measure it, so the polish pace from before stays.
        Open().Remember(measured with { Audio = TimeSpan.FromMinutes(40), Transcribing = TimeSpan.FromMinutes(8), FindingSpeakers = TimeSpan.FromMinutes(4), Polishing = null });

        var kept = Open();
        Assert.Equal(
            "Ready in about 10 minutes",
            FilePace.EstimateText(kept.PaceOf(FinalAsrEngine.Whisper), TimeSpan.FromMinutes(20), polishing: true));
        Assert.Null(kept.PaceOf(FinalAsrEngine.Parakeet));
        Assert.False(kept.IsVideoHidden);
    }

    [Fact]
    public void AHiddenVideoStaysHiddenAfterARestart()
    {
        Open().RememberVideoHidden(true);
        Assert.True(Open().IsVideoHidden);
    }

    [Theory]
    [InlineData("{ not finished")]
    [InlineData("null")]
    [InlineData("""{"Paces":[null,{"Engine":"Whisper","Audio":"00:00:00","Transcribing":"00:01:00"}]}""")]
    public void ADamagedFileIsTheSameAsNothingRemembered(string content)
    {
        File.WriteAllText(Path.Combine(_directory, "transcribe-file-page.json"), content);
        var memory = Open();
        Assert.Null(memory.PaceOf(FinalAsrEngine.Whisper));
        Assert.False(memory.IsVideoHidden);

        memory.RememberVideoHidden(true);
        Assert.True(Open().IsVideoHidden);
    }

    [Fact]
    public void SetUpAndListeningAreCounted()
    {
        var tracker = new FileImportJourneyTracker(() => true, () => TimeSpan.Zero);
        tracker.NoteScreenOpened(isPolishActive: true, polishBlock: null);
        tracker.NoteFilePickedAndReady(FileImportJourneySource.File);
        tracker.NoteStepReached(FileImportJourneyStep.SetUp);
        tracker.NoteAudioPlayed();
        tracker.NoteRepolished();

        var sent = tracker.Complete(FileImportJourneyEnd.StartOver)!.ToProperties();

        Assert.Equal("setup", sent["furthest_step"]);
        Assert.True((bool)sent["played_audio"]!);
        Assert.Equal(1, sent["repolishes"]);
    }

    [Fact]
    public void EveryFileTypeThePageNamesIsOneTheAppTakes()
    {
        Assert.Equal(
            ["mp4", "mov", "m4v", "mkv", "webm", "avi", "wmv", "wav", "mp3", "m4a", "flac", "wma", "mpg"],
            TranscribeFileProblems.Formats);
        Assert.All(TranscribeFileProblems.Formats, type => Assert.True(MediaFileHandoffPolicy.IsSupportedExtension($".{type}"), type));

        var start = ReadApp("Pages", "TranscribeFile", "TranscribeFileStartView.xaml.cs");
        Assert.Contains("foreach (var type in TranscribeFileProblems.Formats)", start, StringComparison.Ordinal);
        Assert.Contains("Text = type, Style = (Style)Application.Current.Resources[\"BrandHelperStyle\"]", start, StringComparison.Ordinal);
        Assert.Contains("Formats.Children.Add(text);", start, StringComparison.Ordinal);
    }

    [Fact]
    public void CleaningASavedFileAgainSaysWhereTheWordsWentAndKeepsAWholeVersion()
    {
        var run = ReadApp("MainWindow.TranscribeFileRun.cs");
        var start = run.IndexOf("CleanSavedFileAgainAsync(FileJob job", StringComparison.Ordinal);
        var again = run[start..run.IndexOf("CleanUnsavedFileAgainAsync(FileJob job", StringComparison.Ordinal)];

        // As each part goes out, not when a new version is kept: a run stopped after one part has sent it.
        var sent = again.IndexOf("document.NoteSent(", StringComparison.Ordinal);
        Assert.InRange(sent, again.IndexOf("OnPart: part =>", StringComparison.Ordinal), again.IndexOf("PrepareRepolishAsync(", StringComparison.Ordinal));

        var whole = again.IndexOf(
            "if (proposal.Note is not null && document.Result is { WasPolished: true, PolishFallbackReason: null })", StringComparison.Ordinal);
        Assert.InRange(whole, 0, again.IndexOf("KeepRepolishAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void AStoppedRunKeepsItsLanguageAndItsSpeakerCount()
    {
        var done = ReadApp("MainWindow.TranscribeFileDone.cs");
        Assert.Contains("HasCountedWords(result.DetectedLanguage ?? result.SpokenLanguage)", done, StringComparison.Ordinal);
        Assert.Contains("new FileDocument(job.Media, result, job.Counts.Speakers)", done, StringComparison.Ordinal);
        Assert.Contains(": speakersHeard ?? 0;", done, StringComparison.Ordinal);
    }

    private static string ReadApp(params string[] path) =>
        File.ReadAllText(Path.Combine([FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", .. path]));

    private Memory Open() => new Memory(Activator.CreateInstance(MemoryType.Value, _directory)!);

    // The tests do not build against the app, which needs the Windows UI. This one file of it needs none.
    private static readonly Lazy<Type> MemoryType = new(() =>
    {
        _ = typeof(FilePaceSample);
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "Services", "FilePageMemory.cs"));
        const string implicitUsings =
            "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq;";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        using var built = new MemoryStream();
        var result = CSharpCompilation.Create(
            "FilePageMemoryUnderTest",
            [CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(implicitUsings)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)).Emit(built);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return Assembly.Load(built.ToArray()).GetType("EnviousWispr.App.Services.FilePageMemory", throwOnError: true)!;
    });

    private sealed class Memory(object real)
    {
        public bool IsVideoHidden => (bool)real.GetType().GetProperty(nameof(IsVideoHidden))!.GetValue(real)!;

        public FilePaceSample? PaceOf(FinalAsrEngine engine) => (FilePaceSample?)Call(nameof(PaceOf), engine);

        public void Remember(FilePaceSample sample) => Call(nameof(Remember), sample);

        public void RememberVideoHidden(bool hidden) => Call(nameof(RememberVideoHidden), hidden);

        private object? Call(string name, object argument) => real.GetType().GetMethod(name)!.Invoke(real, [argument]);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
        {
            current = current.Parent;
        }

        Assert.NotNull(current);
        return current.FullName;
    }
}
