using System.Security.Cryptography;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The small models are kept in the code and ship beside the app. A file that is not the pinned one is
/// refused when it is loaded, and the app goes on with its plain rules without saying so.
/// </summary>
public sealed class SmallModelFilesTests
{
    [Fact]
    public void TheCodeHoldsExactlyTheFilesTheAppExpects()
    {
        var dictionary = DictionaryModelPin.Current;
        var name = ScreenNameModelPin.Current;
        var code = CodeNameModelPin.Current;
        PinnedFile[] pinned = [dictionary.Model, dictionary.Pieces, dictionary.Words, name.Model, name.Vocabulary, code.Model, code.Pieces];

        var held = Directory.GetFiles(SmallModelFiles.Directory)
            .Select(path => new PinnedFile(
                Path.GetFileName(path),
                new FileInfo(path).Length,
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))));

        Assert.Equal(
            pinned.OrderBy(file => file.Name, StringComparer.Ordinal),
            held.OrderBy(file => file.Name, StringComparer.Ordinal));
    }
}

/// <summary>Where the small model files are in a checkout.</summary>
internal static class SmallModelFiles
{
    public static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
        }
    }

    public static string Directory =>
        Path.Combine(RepositoryRoot, "src", "Production", "EnviousWispr.LLM", "SmallModels", "Files");
}
