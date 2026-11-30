using EnviousWispr.Services.Lifecycle;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

public sealed class SingleInstanceActivationChannelTests
{
    [Fact]
    public async Task SecondInstanceRequestsActivationWithoutSendingUserData()
    {
        var key = $"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}";
        await using var channel = new SingleInstanceActivationChannel(key);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ActivationRequested += (_, _) => activated.TrySetResult();
        channel.Start();

        var sent = await SingleInstanceActivationChannel.RequestActivationAsync(
            key,
            TimeSpan.FromSeconds(2));

        Assert.True(sent);
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task MissingPrimaryInstanceFailsWithinBoundedTimeout()
    {
        var sent = await SingleInstanceActivationChannel.RequestActivationAsync(
            $"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}",
            TimeSpan.FromMilliseconds(100));

        Assert.False(sent);
    }

    [Fact]
    public async Task RequestActivationGrantsForegroundRightsAfterConnectAndBeforeServerActivation()
    {
        var key = $"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}";
        await using var channel = new SingleInstanceActivationChannel(key);
        var sequence = new List<string>();
        var gate = new object();
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ActivationRequested += (_, _) =>
        {
            lock (gate)
            {
                sequence.Add("server-activated");
            }

            activated.TrySetResult();
        };
        channel.Start();

        uint? grantedProcessId = null;
        var sent = await SingleInstanceActivationChannel.RequestActivationAsync(
            key,
            TimeSpan.FromSeconds(2),
            allowSetForegroundWindow: pid =>
            {
                lock (gate)
                {
                    grantedProcessId = pid;
                    sequence.Add("allow-foreground");
                }
            });

        Assert.True(sent);
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["allow-foreground", "server-activated"], sequence);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal((uint)Environment.ProcessId, grantedProcessId);
        }
    }

    [Fact]
    public async Task MissingPrimaryInstanceDoesNotGrantForegroundRights()
    {
        var allowInvoked = false;
        var sent = await SingleInstanceActivationChannel.RequestActivationAsync(
            $"EnviousLabs.EnviousWispr.Tests.{Guid.NewGuid():N}",
            TimeSpan.FromMilliseconds(100),
            allowSetForegroundWindow: _ => allowInvoked = true);

        Assert.False(sent);
        Assert.False(allowInvoked);
    }

    [Fact]
    public void WindowActivationSitesRouteThroughBringToFrontWithoutBareShowAndActivate()
    {
        var repositoryRoot = FindRepositoryRoot();
        var appDir = AppXamlSources.AppDirectory(repositoryRoot);
        var lifecycleMethods = CSharpSyntaxTree.ParseText(
                File.ReadAllText(Path.Combine(appDir, "App.TrayAndLifecycle.cs")))
            .GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToArray();
        var navigationMethods = CSharpSyntaxTree.ParseText(
                File.ReadAllText(Path.Combine(appDir, "MainWindow.Navigation.cs")))
            .GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToArray();

        var showMainWindow = lifecycleMethods.Single(m => m.Identifier.ValueText == "ShowMainWindow");
        var showWindowOnPage = lifecycleMethods.Single(m => m.Identifier.ValueText == "ShowWindowOnPage");
        var openPage = navigationMethods.Single(m =>
            m.Identifier.ValueText == "OpenPage" && m.ParameterList.Parameters.Count == 2);

        foreach (var method in new[] { showMainWindow, showWindowOnPage, openPage })
        {
            var invocations = method.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Select(call => call.Expression.ToString())
                .ToArray();
            Assert.Contains(invocations, expr => expr.EndsWith("BringToFront", StringComparison.Ordinal));
            Assert.DoesNotContain(invocations, expr => expr.EndsWith("AppWindow.Show", StringComparison.Ordinal));
            Assert.DoesNotContain(invocations, expr => expr is "Activate" or "_window.Activate");
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
