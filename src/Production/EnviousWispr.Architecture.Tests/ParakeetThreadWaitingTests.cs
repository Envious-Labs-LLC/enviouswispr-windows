using System.Text.RegularExpressions;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// ONNX Runtime's worker threads busy-wait for the next pass unless the session says otherwise. Left on,
/// one short dictation kept the processor busy for seconds after its words were ready (#548).
/// </summary>
public sealed partial class ParakeetThreadWaitingTests
{
    /// <summary>
    /// Read from source because ONNX Runtime's C# API can add a session entry and cannot read one back.
    /// </summary>
    [Fact]
    public void EverySpeechSessionIsBuiltWithThreadWaitingOff()
    {
        var sources = ProductionSources();

        // The speech engine, the check that runs before it (#552) and the small models (#810): each builds its
        // options once, and the two small models share theirs.
        var builders = sources.Where(source => NewSessionOptions().IsMatch(source.Text)).ToArray();
        Assert.Equal(
            ["DictionaryModel.cs", "ParakeetTranscriptionEngine.cs", "SpeechPresenceCheck.cs"],
            builders.Select(source => source.Name).Order(StringComparer.Ordinal));

        // The eight spaces are the method body's own indentation: nothing decides whether this line runs.
        Assert.All(builders, builder =>
        {
            Assert.Single(NewSessionOptions().Matches(builder.Text));
            Assert.Contains(
                "\n        sessionOptions.AddSessionConfigEntry(\"session.intra_op.allow_spinning\", \"0\");\n",
                builder.Text,
                StringComparison.Ordinal);
        });
        Assert.Equal(builders.Length, sources.Sum(source => Regex.Count(source.Text, "allow_spinning")));

        // Every session takes what was built: a session built without options waits again.
        var sessions = sources.SelectMany(source => NewSession().Matches(source.Text)).ToArray();
        Assert.NotEmpty(sessions);
        Assert.All(sessions, session => Assert.EndsWith("sessionOptions);", session.Value, StringComparison.Ordinal));
    }

    /// <summary>
    /// The decoder runs once a token on very small tensors. The encoder is built first, so it keeps every thread.
    /// </summary>
    [Fact]
    public void OnlyTheDecoderSessionIsHeldToOneThread()
    {
        var engine = ProductionSources().Single(source => source.Name == "ParakeetTranscriptionEngine.cs").Text;
        var oneThread = Assert.Single(DecoderOnOneThread().Matches(engine));

        Assert.InRange(engine.IndexOf("encoder = new InferenceSession(", StringComparison.Ordinal), 0, oneThread.Index);
    }

    [GeneratedRegex(@"sessionOptions\.IntraOpNumThreads = 1;\n\s*decoder = new InferenceSession\(")]
    private static partial Regex DecoderOnOneThread();

    [GeneratedRegex(@"new\s+SessionOptions\b")]
    private static partial Regex NewSessionOptions();

    [GeneratedRegex(@"new\s+InferenceSession\([^;]*;")]
    private static partial Regex NewSession();

    private static (string Name, string Text)[] ProductionSources()
    {
        var production = Path.Combine(RepositoryRoot(), "src", "Production");
        return Directory.EnumerateFiles(production, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(production, path)
                .Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj" || part.EndsWith(".Tests", StringComparison.Ordinal)))
            .Select(path => (Path.GetFileName(path), File.ReadAllText(path).ReplaceLineEndings("\n")))
            .ToArray();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Expected to find EnviousWispr.Windows.slnx.");
    }
}
