using System.Xml.Linq;

namespace EnviousWispr.Architecture.Tests;

internal static class AppXamlSources
{
    internal static string AppDirectory(string repositoryRoot) =>
        Path.Combine(repositoryRoot, "src", "Production", "EnviousWispr.App");

    internal static IReadOnlyList<string> MainWindowAndPagePaths(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        var paths = new List<string> { Path.Combine(appDir, "MainWindow.xaml") };
        var pagesDir = Path.Combine(appDir, "Pages");
        if (Directory.Exists(pagesDir))
        {
            paths.AddRange(Directory.EnumerateFiles(pagesDir, "*.xaml", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal));
        }

        paths.AddRange(ProviderControlPaths(repositoryRoot));
        return paths;
    }

    private static readonly string[] ProviderControls = ["OllamaModelsPanel", "ProviderKeyView", "ProviderLogoTile", "ProviderModelView"];

    /// <summary>The rows AI Polish and meeting summaries share: the key, the models and Ollama.</summary>
    internal static IEnumerable<string> ProviderControlPaths(string repositoryRoot) =>
        ProviderControls
            .Select(name => Path.Combine(AppDirectory(repositoryRoot), "Controls", name + ".xaml"));

    /// <summary>The EnviousMeet page with its Summaries tab, which is a file of its own.</summary>
    internal static XDocument LoadMeetingsPageDocument(string repositoryRoot)
    {
        var pages = Path.Combine(AppDirectory(repositoryRoot), "Pages");
        var page = XDocument.Load(Path.Combine(pages, "MeetingsPageView.xaml"));
        page.Root!.Add(XDocument.Load(Path.Combine(pages, "MeetingSummariesView.xaml")).Root);
        return page;
    }

    internal static string ReadMainWindowAndPagesText(string repositoryRoot) =>
        string.Join("\n", MainWindowAndPagePaths(repositoryRoot).Select(File.ReadAllText));

    internal static XDocument LoadMainWindowAndPagesDocument(string repositoryRoot)
    {
        var paths = MainWindowAndPagePaths(repositoryRoot);
        var root = XDocument.Load(paths[0]);
        var rootElement = root.Root!;
        foreach (var pagePath in paths.Skip(1))
        {
            var pageDoc = XDocument.Load(pagePath);
            if (pageDoc.Root is not null)
            {
                rootElement.Add(pageDoc.Root);
            }
        }

        return root;
    }

    internal static IReadOnlyList<string> OverlayAndViewPaths(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        var paths = new List<string> { Path.Combine(appDir, "DictationOverlayWindow.xaml") };
        var overlayDir = Path.Combine(appDir, "Overlay");
        if (Directory.Exists(overlayDir))
        {
            paths.AddRange(Directory.EnumerateFiles(overlayDir, "*.xaml", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.Ordinal));
        }

        return paths;
    }

    internal static XDocument LoadOverlayAndViewsDocument(string repositoryRoot)
    {
        var paths = OverlayAndViewPaths(repositoryRoot);
        var root = XDocument.Load(paths[0]);
        var rootElement = root.Root!;
        foreach (var viewPath in paths.Skip(1))
        {
            var viewDoc = XDocument.Load(viewPath);
            if (viewDoc.Root is not null)
            {
                rootElement.Add(viewDoc.Root);
            }
        }

        return root;
    }

    internal static string LoadOverlayCodeText(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        var paths = new List<string>();
        paths.AddRange(Directory.EnumerateFiles(appDir, "DictationOverlayWindow*.cs", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal));
        var overlayDir = Path.Combine(appDir, "Overlay");
        if (Directory.Exists(overlayDir))
        {
            paths.AddRange(Directory.EnumerateFiles(overlayDir, "*.cs", SearchOption.TopDirectoryOnly)
                .Order(StringComparer.Ordinal));
        }

        var catalogPath = Path.Combine(
            repositoryRoot, "src", "Production", "EnviousWispr.Core", "Presentation", "OverlayPillCatalog.cs");
        if (File.Exists(catalogPath))
        {
            paths.Add(catalogPath);
        }

        return string.Join("\n", paths.Select(File.ReadAllText));
    }

    internal static string ReadMainWindowOnboardingCodeText(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        var paths = Directory.EnumerateFiles(appDir, "MainWindow.Onboarding*.cs", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal);
        return string.Join("\n", paths.Select(File.ReadAllText));
    }

    internal static IEnumerable<string> MainWindowHistoryPaths(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        return Directory.EnumerateFiles(appDir, "MainWindow.History*.cs", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal);
    }

    internal static string ReadMainWindowHistoryCodeText(string repositoryRoot) =>
        string.Join("\n", MainWindowHistoryPaths(repositoryRoot).Select(File.ReadAllText));

    internal static IEnumerable<string> AppModelDeliveryPaths(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        return Directory.EnumerateFiles(appDir, "App.ModelDelivery*.cs", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal);
    }

    internal static string ReadAppModelDeliveryCodeText(string repositoryRoot) =>
        string.Join("\n", AppModelDeliveryPaths(repositoryRoot).Select(File.ReadAllText));

    internal static IEnumerable<string> MainWindowShellPaths(string repositoryRoot)
    {
        var appDir = AppDirectory(repositoryRoot);
        return
        [
            Path.Combine(appDir, "MainWindow.xaml.cs"),
            Path.Combine(appDir, "MainWindow.Navigation.cs"),
            Path.Combine(appDir, "MainWindow.ChromeAndFeedback.cs"),
        ];
    }

    internal static string ReadMainWindowShellCodeText(string repositoryRoot) =>
        string.Join("\n", MainWindowShellPaths(repositoryRoot).Select(File.ReadAllText));
}
