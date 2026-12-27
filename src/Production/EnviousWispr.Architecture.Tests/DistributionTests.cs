using System.Xml.Linq;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using Windows.ApplicationModel;
using Windows.Services.Store;

namespace EnviousWispr.Architecture.Tests;

public sealed class DistributionTests
{
    [Fact]
    public void ReleaseIdentitiesAreIsolatedAcrossEveryChannel()
    {
        var identities = Enum.GetValues<ReleaseChannel>()
            .Select(ReleaseIdentity.For)
            .ToArray();

        Assert.Equal(identities.Length, identities.Select(item => item.ChannelName).Distinct().Count());
        Assert.Equal(identities.Length, identities.Select(item => item.DataDirectoryName).Distinct().Count());
        Assert.Equal(identities.Length, identities.Select(item => item.SingleInstanceKey).Distinct().Count());
    }

    [Theory]
    [InlineData("stable", ReleaseChannel.Stable)]
    [InlineData("win-x64-founder", ReleaseChannel.Founder)]
    [InlineData("BETA", ReleaseChannel.Beta)]
    public void ReleaseIdentityParserAcceptsOnlyBoundedChannels(
        string value,
        ReleaseChannel expected)
    {
        Assert.True(ReleaseIdentity.TryParse(value, out var identity));
        Assert.Equal(expected, identity.Channel);
    }

    [Fact]
    public void ReleaseIdentityParserFailsClosedToStable()
    {
        Assert.False(ReleaseIdentity.TryParse("nightly", out var identity));
        Assert.Equal(ReleaseIdentity.Stable, identity);
    }

    /// <summary>
    /// EVERY STATE THE STORE CAN END AN INSTALL ON, WRITTEN OUT. Only Completed is an install and only
    /// Canceled is the person saying no; the rest left this copy unchanged. The table is literal and must
    /// cover the Store's whole enum, so a state a later SDK adds fails here until someone decides what it
    /// means, rather than falling silently into the default.
    /// </summary>
    [Fact]
    public void EveryStoreInstallStateMapsToTheStatusThePersonSees()
    {
        var expected = new Dictionary<StorePackageUpdateState, UpdateOperationStatus>
        {
            [StorePackageUpdateState.Pending] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.Downloading] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.Deploying] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.Completed] = UpdateOperationStatus.Installing,
            [StorePackageUpdateState.Canceled] = UpdateOperationStatus.Cancelled,
            [StorePackageUpdateState.OtherError] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.ErrorLowBattery] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.ErrorWiFiRecommended] = UpdateOperationStatus.Failed,
            [StorePackageUpdateState.ErrorWiFiRequired] = UpdateOperationStatus.Failed,
        };

        Assert.Equal(
            Enum.GetValues<StorePackageUpdateState>().Order(),
            expected.Keys.Order());
        foreach (var (state, status) in expected)
        {
            Assert.Equal(status, StoreUpdateOutcome.FromInstall(state));
        }
    }

    [Fact]
    public void ACheckWithNothingOfferedIsNoUpdateAndNamesTheInstalledVersion()
    {
        var result = StoreUpdateOutcome.FromCheck([], "0.19.0.0");

        Assert.Equal(new UpdateOperationResult(UpdateOperationStatus.NoUpdate, "0.19.0.0"), result);
        Assert.False(result.CanApply);
    }

    /// <summary>
    /// THE NEWEST BY NUMBER, WHATEVER THE ORDER. Each pair differs in one part only, and the smaller one
    /// sorts later as text (9 after 10), so a first-item or string comparison picks the wrong version.
    /// </summary>
    [Theory]
    [InlineData(new ushort[] { 1, 9, 0, 0 }, new ushort[] { 1, 10, 0, 0 }, "1.10.0.0")]
    [InlineData(new ushort[] { 1, 2, 9, 0 }, new ushort[] { 1, 2, 10, 0 }, "1.2.10.0")]
    [InlineData(new ushort[] { 1, 2, 3, 9 }, new ushort[] { 1, 2, 3, 10 }, "1.2.3.10")]
    [InlineData(new ushort[] { 9, 65535, 65535, 65535 }, new ushort[] { 10, 0, 0, 0 }, "10.0.0.0")]
    public void ACheckOffersTheNewestVersionInEitherOrder(ushort[] older, ushort[] newer, string expected)
    {
        var olderVersion = new PackageVersion(older[0], older[1], older[2], older[3]);
        var newerVersion = new PackageVersion(newer[0], newer[1], newer[2], newer[3]);

        foreach (var offered in new[] { new[] { olderVersion, newerVersion }, new[] { newerVersion, olderVersion } })
        {
            var result = StoreUpdateOutcome.FromCheck(offered, "0.19.0.0");

            Assert.Equal(new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, expected), result);
            Assert.True(result.CanApply);
        }
    }

    /// <summary>Only an update the Store has offered can be installed; every other answer leaves Install off.</summary>
    [Fact]
    public void OnlyAnAvailableUpdateCanBeApplied()
    {
        var applicable = Enum.GetValues<UpdateOperationStatus>()
            .Where(status => new UpdateOperationResult(status, "1.0.0.0").CanApply)
            .ToArray();

        Assert.Equal(new[] { UpdateOperationStatus.UpdateAvailable }, applicable);
    }

    [Fact]
    public void EveryStartupTaskStateMapsToTheStatusThePersonSees()
    {
        var expected = new Dictionary<StartupTaskState, StartupRegistrationStatus>
        {
            [StartupTaskState.Disabled] = StartupRegistrationStatus.Disabled,
            [StartupTaskState.DisabledByUser] = StartupRegistrationStatus.DisabledByUser,
            [StartupTaskState.Enabled] = StartupRegistrationStatus.Enabled,
            [StartupTaskState.DisabledByPolicy] = StartupRegistrationStatus.DisabledByPolicy,
            [StartupTaskState.EnabledByPolicy] = StartupRegistrationStatus.EnabledByPolicy,
        };

        Assert.Equal(
            Enum.GetValues<StartupTaskState>().Order(),
            expected.Keys.Order());
        foreach (var (state, status) in expected)
        {
            Assert.Equal(status, WindowsStartupRegistration.FromTaskState(state));
        }
    }

    [Fact]
    public async Task PackagedStartupTaskQueriesEnviousWisprStartupAndTogglesWithoutTouchingRegistry()
    {
        var task = new FakePackagedStartupTask(StartupTaskState.Disabled);
        var registry = new FakeStartupRegistryStore();
        string? requestedTaskId = null;
        var registration = new WindowsStartupRegistration(
            isPackaged: () => true,
            getStartupTask: (taskId, _) =>
            {
                requestedTaskId = taskId;
                return Task.FromResult<IPackagedStartupTask>(task);
            },
            registry,
            executablePath: () => @"C:\Program Files\WindowsApps\EnviousWispr\EnviousWispr.App.exe");

        var initial = await registration.GetStatusAsync();
        Assert.Equal(WindowsStartupRegistration.StartupTaskId, requestedTaskId);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: true), initial);
        Assert.False(initial.IsEnabled);
        Assert.True(initial.CanToggle);

        var enabled = await registration.SetEnabledAsync(true);
        Assert.Equal(1, task.EnableRequests);
        Assert.Equal(0, task.DisableCalls);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Enabled, IsPackaged: true), enabled);
        Assert.True(enabled.IsEnabled);

        var disabled = await registration.SetEnabledAsync(false);
        Assert.Equal(1, task.EnableRequests);
        Assert.Equal(1, task.DisableCalls);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: true), disabled);
        Assert.False(disabled.IsEnabled);
        Assert.Equal(0, registry.Reads);
        Assert.Equal(0, registry.Writes);
        Assert.Equal(0, registry.Deletes);
    }

    [Fact]
    public async Task PackagedStartupTaskHonorsDisabledByUserAndNeverCallsRequestEnableOrRegistry()
    {
        var task = new FakePackagedStartupTask(StartupTaskState.DisabledByUser);
        var registry = new FakeStartupRegistryStore();
        var registration = new WindowsStartupRegistration(
            isPackaged: () => true,
            getStartupTask: (_, _) => Task.FromResult<IPackagedStartupTask>(task),
            registry,
            executablePath: () => @"C:\Program Files\WindowsApps\EnviousWispr\EnviousWispr.App.exe");

        var status = await registration.GetStatusAsync();
        Assert.Equal(StartupRegistrationStatus.DisabledByUser, status.Status);
        Assert.False(status.IsEnabled);
        Assert.False(status.CanToggle);
        Assert.True(status.NeedsWindowsStartupSettings);

        var attemptedEnable = await registration.SetEnabledAsync(true);
        Assert.Equal(StartupRegistrationStatus.DisabledByUser, attemptedEnable.Status);
        Assert.Equal(0, task.EnableRequests);
        Assert.Equal(0, task.DisableCalls);
        Assert.Equal(0, registry.Writes);
        Assert.Equal(0, registry.Deletes);
    }

    [Theory]
    [InlineData(StartupTaskState.DisabledByPolicy, StartupRegistrationStatus.DisabledByPolicy, false)]
    [InlineData(StartupTaskState.EnabledByPolicy, StartupRegistrationStatus.EnabledByPolicy, true)]
    public async Task PackagedStartupTaskHonorsPolicyStatesWithoutMutating(
        StartupTaskState state,
        StartupRegistrationStatus expectedStatus,
        bool expectedEnabled)
    {
        var task = new FakePackagedStartupTask(state);
        var registry = new FakeStartupRegistryStore();
        var registration = new WindowsStartupRegistration(
            isPackaged: () => true,
            getStartupTask: (_, _) => Task.FromResult<IPackagedStartupTask>(task),
            registry,
            executablePath: () => @"C:\Program Files\WindowsApps\EnviousWispr\EnviousWispr.App.exe");

        var toggled = await registration.SetEnabledAsync(!expectedEnabled);
        Assert.Equal(expectedStatus, toggled.Status);
        Assert.Equal(expectedEnabled, toggled.IsEnabled);
        Assert.False(toggled.CanToggle);
        Assert.Equal(0, task.EnableRequests);
        Assert.Equal(0, task.DisableCalls);
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public async Task UnpackagedStartupRegistrationFallsBackToPerUserRunRegistryCleanly()
    {
        var registry = new FakeStartupRegistryStore();
        var packagedCalls = 0;
        var registration = new WindowsStartupRegistration(
            isPackaged: () => false,
            getStartupTask: (_, _) =>
            {
                packagedCalls++;
                throw new InvalidOperationException("Unpackaged startup must not call StartupTask.");
            },
            registry,
            executablePath: () => @"C:\TestProfile\AppData\Local\EnviousWispr\EnviousWispr.App.exe");

        var initial = await registration.GetStatusAsync();
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: false), initial);

        var enabled = await registration.SetEnabledAsync(true);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Enabled, IsPackaged: false), enabled);
        Assert.Equal("\"C:\\TestProfile\\AppData\\Local\\EnviousWispr\\EnviousWispr.App.exe\"", registry.Command);

        var disabled = await registration.SetEnabledAsync(false);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: false), disabled);
        Assert.Null(registry.Command);
        Assert.Equal(0, packagedCalls);
    }

    [Fact]
    public async Task UnpackagedStartupRegistrationTreatsRunCommandForAnotherExecutableAsDisabled()
    {
        const string legacyWpfCommand = "\"C:\\TestProfile\\AppData\\Local\\EnviousWispr-WpfProof\\EnviousWispr.exe\"";
        const string winUiExecutable = @"C:\TestProfile\AppData\Local\EnviousWispr\EnviousWispr.App.exe";

        var registry = new FakeStartupRegistryStore();
        registry.WriteCommand(legacyWpfCommand);
        var registration = new WindowsStartupRegistration(
            isPackaged: () => false,
            getStartupTask: (_, _) => throw new InvalidOperationException("Unpackaged startup must not call StartupTask."),
            registry,
            executablePath: () => winUiExecutable);

        // A Run entry pointing to a different executable (such as the preserved WPF proof) must not report this copy as enabled.
        var initial = await registration.GetStatusAsync();
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: false), initial);

        // Turning startup off for this copy when it is not the registered executable leaves the other executable's entry intact.
        var disabled = await registration.SetEnabledAsync(false);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Disabled, IsPackaged: false), disabled);
        Assert.Equal(legacyWpfCommand, registry.Command);
        Assert.Equal(0, registry.Deletes);

        // Turning startup on for this copy claims the Run entry with this executable's path.
        var enabled = await registration.SetEnabledAsync(true);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.Enabled, IsPackaged: false), enabled);
        Assert.Equal($"\"{winUiExecutable}\"", registry.Command);
    }

    [Fact]
    public async Task UnpackagedStartupRegistrationRespectsWindowsStartupApprovedDisabledState()
    {
        const string winUiExecutable = @"C:\TestProfile\AppData\Local\EnviousWispr\EnviousWispr.App.exe";
        var registry = new FakeStartupRegistryStore { Approved = false };
        registry.WriteCommand($"\"{winUiExecutable}\"");
        var registration = new WindowsStartupRegistration(
            isPackaged: () => false,
            getStartupTask: (_, _) => throw new InvalidOperationException("Unpackaged startup must not call StartupTask."),
            registry,
            executablePath: () => winUiExecutable);

        var status = await registration.GetStatusAsync();
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.DisabledByUser, IsPackaged: false), status);
        Assert.False(status.IsEnabled);
        Assert.False(status.CanToggle);
        Assert.True(status.NeedsWindowsStartupSettings);

        var attemptedEnable = await registration.SetEnabledAsync(true);
        Assert.Equal(new StartupRegistrationResult(StartupRegistrationStatus.DisabledByUser, IsPackaged: false), attemptedEnable);

        // The production WinUI app registers its own Run value name so it never collides with the preserved WPF proof.
        Assert.Equal("EnviousWispr.App", WindowsStartupRegistration.RunRegistryValueName);
        Assert.NotEqual("EnviousWispr", WindowsStartupRegistration.RunRegistryValueName);

        Assert.True(WindowsStartupRegistration.IsStartupApprovedValue(null));
        Assert.True(WindowsStartupRegistration.IsStartupApprovedValue([0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]));
        Assert.False(WindowsStartupRegistration.IsStartupApprovedValue([0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]));
        Assert.False(WindowsStartupRegistration.IsStartupApprovedValue([0x03, 0x00, 0x00, 0x00, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x01]));
    }

    [Fact]
    public void PackageManifestDeclaresEnviousWisprStartupTaskDisabledByDefault()
    {
        var manifestPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Production",
            "EnviousWispr.App",
            "Package.appxmanifest");
        var document = XDocument.Load(manifestPath);
        XNamespace desktop = "http://schemas.microsoft.com/appx/manifest/desktop/windows10";

        var startupTask = document.Descendants(desktop + "StartupTask").Single();
        Assert.Equal(WindowsStartupRegistration.StartupTaskId, (string?)startupTask.Attribute("TaskId"));
        Assert.Equal("false", (string?)startupTask.Attribute("Enabled"));

        XNamespace uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
        var executionAlias = document.Descendants(uap5 + "ExecutionAlias").Single();
        Assert.Equal("EnviousWispr.exe", (string?)executionAlias.Attribute("Alias"));
    }

    [Fact]
    public void UninstallingKeepsTheDataFolderTheAppSaysItKeeps()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "Package.appxmanifest"));
        XNamespace virtualization = "http://schemas.microsoft.com/appx/manifest/virtualization/windows10";

        // Without this the Store package's writes go into the package's own store, which uninstalling removes. #759.
        var excluded = document.Descendants(virtualization + "ExcludedDirectory").Select(entry => entry.Value).ToArray();
        Assert.Equal([@"$(KnownFolder:LocalAppData)\Envious Labs\EnviousWispr"], excluded);
        Assert.Contains(document.Descendants(), element => (string?)element.Attribute("Name") == "unvirtualizedResources");
    }

    [Fact]
    public void PackageManifestRequiresTheVisualCppRuntimeTheNativeEnginesNeed()
    {
        var document = XDocument.Load(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Production",
            "EnviousWispr.App",
            "Package.appxmanifest"));
        XNamespace foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";

        var runtime = document.Descendants(foundation + "PackageDependency")
            .Single(dependency => (string?)dependency.Attribute("Name") == "Microsoft.VCLibs.140.00.UWPDesktop");
        Assert.Equal(
            "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US",
            (string?)runtime.Attribute("Publisher"));

        // ONNX Runtime and llama.cpp rely on the 14.40 mutex layout, so an older runtime can crash them.
        Assert.True(Version.Parse((string)runtime.Attribute("MinVersion")!) >= new Version(14, 0, 33728, 0));
    }

    // Setup refuses a Windows older than the runtime it was packed for, and only if it was told one. Velopack
    // reads "11" as build 22000, so its refusal names Windows 11. Ref: #733.
    [Fact]
    public void TheDirectInstallerRefusesAWindowsOlderThanTheProductRunsOn()
    {
        var root = FindRepositoryRoot();

        Assert.Contains("--runtime 'win11-x64'", File.ReadAllText(Path.Combine(root, "scripts", "package-direct.ps1")), StringComparison.Ordinal);
        Assert.Contains(
            "<TargetPlatformMinVersion>10.0.22000.0</TargetPlatformMinVersion>",
            File.ReadAllText(Path.Combine(root, "src", "Production", "Directory.Build.props")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void EgOneRuntimeLocatorEnforcesBundledServerForStoreInstallAndPreservesUnpackagedFallback()
    {
        const string baseDir = @"C:\Program Files\WindowsApps\EnviousLabsLLC.EnviousWispr_0.19.0.0_x64";
        const string dataDir = @"C:\TestProfile\AppData\Local\Envious Labs\EnviousWispr";
        var bundled = Path.Combine(baseDir, "runtime", "llama-server.exe");
        var provisioned = Path.Combine(dataDir, "runtime", "llama.cpp", "llama-server.exe");

        // Store-installed (packaged) builds must ALWAYS resolve to the signed package's bundled
        // runtime\llama-server.exe even if a binary exists in the writable data directory or an
        // environment override is present (policy 10.2.2).
        const string uatOverride = @"C:\UAT\llama-server.exe";
        var packagedResolved = EgOneRuntimeLocator.ResolveServerExecutable(
            baseDir,
            dataDir,
            isReleasedCopy: true,
            environmentOverride: uatOverride,
            fileExists: path => path == provisioned);
        Assert.Equal(bundled, packagedResolved);

        // Unpackaged developer builds prefer the founder-provisioned data-directory runtime first
        // even when a bundled copy is also present, falling back to bundled only when the data-directory
        // copy does not exist (.claude/knowledge/distribution.md:45-46).
        var unpackagedProvisionedFirst = EgOneRuntimeLocator.ResolveServerExecutable(
            baseDir,
            dataDir,
            isReleasedCopy: false,
            environmentOverride: null,
            fileExists: _ => true);
        Assert.Equal(provisioned, unpackagedProvisionedFirst);

        var unpackagedBundledFallback = EgOneRuntimeLocator.ResolveServerExecutable(
            baseDir,
            dataDir,
            isReleasedCopy: false,
            environmentOverride: null,
            fileExists: _ => false);
        Assert.Equal(bundled, unpackagedBundledFallback);

        // Explicit environment override applies only to unpackaged UAT harnesses.
        var overridden = EgOneRuntimeLocator.ResolveServerExecutable(
            baseDir,
            dataDir,
            isReleasedCopy: false,
            environmentOverride: uatOverride,
            fileExists: _ => true);
        Assert.Equal(uatOverride, overridden);
    }

    [Theory]
    [InlineData(true, null, InstallOrigin.MicrosoftStore)]
    [InlineData(true, "direct", InstallOrigin.MicrosoftStore)]
    [InlineData(false, "direct", InstallOrigin.DirectDownload)]
    [InlineData(false, "Direct", InstallOrigin.Development)]
    [InlineData(false, "", InstallOrigin.Development)]
    [InlineData(false, null, InstallOrigin.Development)]
    public void InstallOriginComesFromPackageIdentityFirstAndThenTheBuild(
        bool hasPackageIdentity,
        string? embeddedOrigin,
        InstallOrigin expected)
    {
        var origin = InstallOrigins.Resolve(hasPackageIdentity, embeddedOrigin);

        Assert.Equal(expected, origin);
        Assert.Equal(expected != InstallOrigin.Development, origin.IsReleased());
    }

    [Theory]
    [InlineData("0.19.1-beta.1+3e71e5e6a0b1", "0.19.1-beta.1")]
    [InlineData(" 0.19.1 ", "0.19.1")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void DisplayVersionKeepsThePrereleaseAndDropsTheSourceRevision(string? informationalVersion, string? expected) =>
        Assert.Equal(expected, InstallOrigins.DisplayVersion(informationalVersion));

    [Theory]
    [InlineData(InstallOrigin.MicrosoftStore, "msix", "production")]
    [InlineData(InstallOrigin.DirectDownload, "direct", "production")]
    [InlineData(InstallOrigin.Development, "unpackaged", "development")]
    public void DiagnosticsNameTheInstallOriginAndCountEveryReleasedCopyAsProduction(
        InstallOrigin origin,
        string packaging,
        string environment)
    {
        var identity = WindowsObservabilityIdentity.CreateDefault(ReleaseIdentity.Stable, installOrigin: origin, appVersion: "0.19.1");

        Assert.Equal(packaging, identity.Packaging);
        Assert.Equal(environment, identity.Environment);
    }

    [Fact]
    public void ADirectDownloadIsNeverToldThatTheMicrosoftStoreUpdatesIt()
    {
        var direct = UpdateSourcePresentation.InstalledSentence(InstallOrigin.DirectDownload, "0.19.1-beta.1");

        Assert.Contains("0.19.1-beta.1", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("Store", direct, StringComparison.Ordinal);
        Assert.DoesNotContain("Store", UpdateSourcePresentation.DirectDownloadSourceText, StringComparison.Ordinal);
        Assert.Contains(
            "Microsoft Store",
            UpdateSourcePresentation.InstalledSentence(InstallOrigin.MicrosoftStore, "0.19.1.0"),
            StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    private sealed class FakePackagedStartupTask(StartupTaskState initialState) : IPackagedStartupTask
    {
        public StartupTaskState State { get; private set; } = initialState;

        public StartupTaskState NextEnableState { get; init; } = StartupTaskState.Enabled;

        public int EnableRequests { get; private set; }

        public int DisableCalls { get; private set; }

        public Task<StartupTaskState> RequestEnableAsync(CancellationToken cancellationToken = default)
        {
            EnableRequests++;
            State = NextEnableState;
            return Task.FromResult(State);
        }

        public void Disable()
        {
            DisableCalls++;
            State = StartupTaskState.Disabled;
        }
    }

    private sealed class FakeStartupRegistryStore : IStartupRegistryStore
    {
        public string? Command { get; private set; }

        public bool Approved { get; set; } = true;

        public int Reads { get; private set; }

        public int Writes { get; private set; }

        public int Deletes { get; private set; }

        public string? ReadCommand()
        {
            Reads++;
            return Command;
        }

        public bool IsApproved() => Approved;

        public void WriteCommand(string command)
        {
            Writes++;
            Command = command;
        }

        public void DeleteCommand()
        {
            Deletes++;
            Command = null;
        }
    }
}
