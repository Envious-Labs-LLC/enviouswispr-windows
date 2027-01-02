using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

/// <summary>"Delete all EnviousWispr data" names every kind of data the app keeps in its data folder. Ref: #604.</summary>
/// <remarks>
/// Reads the App project's source. Every place that builds a name under the data folder, or hands the folder to
/// another component, is listed here with the words of the dialog that cover it, or with why there is nothing to
/// name. A new one fails until someone decides.
///
/// ITS LIMIT: a component that already has the folder can create a new file inside it, and this does not see that.
/// </remarks>
public sealed class DeleteAllDataNamingTests
{
    private static readonly string[] DataFolderNames = ["_dataDirectory", "dataDirectory", "FeedbackDataDirectory", "DataDirectory"];

    // What the folder keeps of the person's, and the words of the dialog that name it.
    private static readonly Dictionary<string, string> Named = new(StringComparer.Ordinal)
    {
        ["Path.Combine \"history.db\""] = "dictation history",
        ["Path.Combine \"history.json\""] = "dictation history",
        ["Path.Combine \"transcripts\" \".timings\""] = "dictation history",
        ["Path.Combine \"recovery.json\""] = "recovered text",
        ["Path.Combine \"recordings\" \"dictations\""] = "saved dictation recordings",
        ["Path.Combine RecoverySpoolConstants.DirectoryName"] = "saved dictation recordings",
        ["Path.Combine \"Meetings\""] = "saved meetings",
        ["Path.Combine \"settings.json\""] = "settings",
        // InterfaceLanguageStartup asks for the folder to keep the app's language there, a one-word setting.
        ["dataDirectory()"] = "settings",
        ["Path.Combine \"user-data.json\""] = "words, snippets",
        ["ProfileImportBackups.ReplaceKeepingACopy"] = "copies kept before an import",
        ["ProfileImportBackups.DirectoryIn"] = "copies kept before an import",
        ["AppImportScratch.UseDataDirectory"] = "words, snippets",
        ["Path.Combine JsonLearnMemoryStore.FileName"] = "learned from your corrections",
        ["Path.Combine \"models\""] = "speech and polish models",
        ["Path.Combine \"models\" normalizedId"] = "speech and polish models",
        ["EgOneRuntimeLocator.ResolveModelFile"] = "speech and polish models",
        ["EgOneRuntimeLocator.ResolveServerExecutable"] = "speech and polish models",
        ["EgMRuntimeLocator.DefaultModelDirectory"] = "speech and polish models",
        ["EgMRuntimeLocator.ResolveServerExecutable"] = "speech and polish models",
        ["Path.Combine \"diagnostics\" \"app.jsonl\""] = "Diagnostic logs",
        ["new ObsidianDestination"] = "note app settings",
        ["new NotionDestination"] = "note app settings",
        ["new OneNoteDestination"] = "note app settings",
        ["new NoteClientStore"] = "note app settings",
        ["new FeedbackDraftStore"] = "feedback you have not sent",
        ["new FeedbackOutbox"] = "feedback you have not sent",
        ["Path.Combine ChatGptSessionFileName"] = "ChatGPT and Notion sign-ins",
        ["Path.Combine ChatGptHostIdFileName"] = "ChatGPT and Notion sign-ins",
    };

    // Uses with nothing to name: the app's own bookkeeping, checks, and passing the folder on.
    private static readonly Dictionary<string, string> NothingToName = new(StringComparer.Ordinal)
    {
        ["Path.Combine \"run-state.json\""] = "whether the last run closed cleanly",
        ["Path.Combine \"speech-warmup.json\""] = "which speech model has been warmed up",
        ["new FilePageMemory"] = "hands the folder to the store below",
        ["Path.Combine FilePageMemory.FileName"] = "how long each speech model took on a file, and whether the video is hidden",
        ["Path.Combine JsonStarCardStore.FileName"] = "whether the GitHub star card was shown",
        ["Path.Combine JsonOtherAudioHoldJournalStore.DefaultDirectoryName"] = "other apps' volume to put back",
        ["new SetupRulesRefreshService"] = "downloaded first-run setup rules",
        ["OnboardingCheckpointStore.ForDataDirectory"] = "where first-run setup stopped",
        ["WindowsObservabilityService.CreateFromEnvironment"] = "an anonymous telemetry id",
        ["new WindowsSystemResourceProbe"] = "reads free disk space",
        ["RetiredCudaRuntimeCleanup.Run"] = "removes a runtime the app no longer uses",
        ["DirectUpdatePolicy.UpdatesDirectory"] = "our own Setup, downloaded for an update and removed after it",
        ["DataDirectoryEraser.CanErase"] = "the deletion itself",
        ["DataDirectoryEraser.Erase"] = "the deletion itself",
        ["DataDirectoryEraser.TakeLeftover"] = "the deletion itself",
        ["DataDirectoryEraser.WriteLeftover"] = "the deletion itself",
        ["ExportDestinationGuard.IsInsideDataDirectory"] = "refuses an export into the folder",
        ["Path.GetFullPath"] = "reads the folder setting",
        ["string.IsNullOrWhiteSpace"] = "a check",
        ["new WindowLaunch"] = "hands the folder to the window",
        ["new WindowSystemHost"] = "hands the folder to the window",
        ["!string.IsNullOrWhiteSpace(FeedbackDataDirectory) ? FeedbackDataDirectory : _dataDirectory"] = "picks the folder of the feedback draft, named above",
    };

    [Fact]
    public void EveryUseOfTheDataFolderIsNamedInTheDeleteDialogOrExplained()
    {
        var found = UsesOfTheDataFolder();
        var listed = Named.Keys.Concat(NothingToName.Keys).ToArray();

        var unlisted = found.Except(listed).Order(StringComparer.Ordinal).ToArray();
        Assert.True(unlisted.Length == 0,
            "New use of the data folder. Name what it keeps in DeleteAllDataConfirmation (MainWindow.YourData.cs) "
            + "and list it here:\n" + string.Join("\n", unlisted));
        Assert.Equal([], listed.Except(found).Order(StringComparer.Ordinal));

        var bullets = Confirmation().Split('\n').Where(line => line.StartsWith('•')).ToArray();
        Assert.All(Named.Values.Distinct(), words =>
            Assert.Contains(bullets, line => line.Contains(words, StringComparison.Ordinal)));
    }

    private static string Confirmation()
    {
        var value = Parse(Path.Combine(AppDirectory(), "MainWindow.YourData.cs")).DescendantNodes()
            .OfType<PropertyDeclarationSyntax>()
            .Single(property => property.Identifier.ValueText == "DeleteAllDataConfirmation").ExpressionBody!.Expression;
        return string.Concat(value.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Select(literal => literal.Token.ValueText));
    }

    private static string[] UsesOfTheDataFolder() =>
        Directory.EnumerateFiles(AppDirectory(), "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(AppDirectory(), path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .SelectMany(path => Parse(path).DescendantNodes().OfType<IdentifierNameSyntax>())
            .Where(name => DataFolderNames.Contains(name.Identifier.ValueText) && name.Parent is not NameColonSyntax)
            .Select(Use)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    // What one mention of the folder does with it; null when the same path only moves between its own names.
    private static string? Use(IdentifierNameSyntax name)
    {
        ExpressionSyntax value = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? member : name;
        if (value.Parent is AssignmentExpressionSyntax assignment &&
            (assignment.Left == value || DataFolderNames.Contains(assignment.Left.ToString().Split('.')[^1])))
        {
            return null;
        }

        if (value.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax list } argument)
        {
            return value.Parent!.NormalizeWhitespace().ToString();
        }

        var target = list.Parent switch
        {
            InvocationExpressionSyntax call => call.Expression.ToString(),
            ObjectCreationExpressionSyntax creation => $"new {creation.Type}",
            _ => list.Parent!.NormalizeWhitespace().ToString(),
        };
        return target == "Path.Combine" && list.Arguments.IndexOf(argument) == 0
            ? $"Path.Combine {string.Join(" ", list.Arguments.Skip(1).Select(part => part.Expression.ToString()))}"
            : target;
    }

    private static SyntaxNode Parse(string path) => CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();

    private static string AppDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return AppXamlSources.AppDirectory(directory.FullName);
    }
}
