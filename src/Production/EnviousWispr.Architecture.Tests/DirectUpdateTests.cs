using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.History;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A copy installed from our website finds, downloads and accepts only its own newer Setup. Ref: #42.</summary>
/// <remarks>
/// WHAT IS NOT PROVED HERE: that our own signed Setup is accepted. The machine that runs this has none, so the publisher
/// ID, the version rule and Windows' answer are each checked, and an update of a signed test build checks them together.
/// </remarks>
public sealed class DirectUpdateTests : IDisposable
{
    private const string EmDash = "\u2014";
    private const string EnDash = "\u2013";
    private const string SetupAddress = "https://github.com/owner/repo/releases/download/v1.2.3/EnviousWispr-1.2.3-Setup.exe";
    private const string GoodSha256 = "0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef0123";

    private static readonly byte[] SetupBytes = Encoding.ASCII.GetBytes("a small stand-in for the bytes of Setup");
    private static readonly TimeSpan ShortLimit = TimeSpan.FromMilliseconds(100);

    private readonly string _folder = Directory.CreateTempSubdirectory("EnviousWispr.DirectUpdate.").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void AGoodManifestBecomesAnOffer()
    {
        var offer = DirectUpdatePolicy.ParseManifest(Manifest());

        Assert.NotNull(offer);
        Assert.Equal("1.2.3", offer.Version.ToDisplayString());
        Assert.Equal(new Uri(SetupAddress), offer.Address);
        Assert.Equal(1000L, offer.Size);

        byte[] marked = [0xEF, 0xBB, 0xBF, .. Manifest()];
        Assert.Equal(offer, DirectUpdatePolicy.ParseManifest(marked));
    }

    [Theory]
    [InlineData("version", null)]
    [InlineData("version", "7")]
    [InlineData("version", "\"\"")]
    [InlineData("version", "\"1\"")]
    [InlineData("version", "\"latest\"")]
    [InlineData("version", "\"1.2.3/../../evil\"")]
    [InlineData("version", "\"1.2.3-..\"")]
    [InlineData("version", "\"1.2.3-beta_1\"")]
    [InlineData("version", "\"65536.0.0\"")]
    [InlineData("version", "\"2147483647.0.0\"")]
    [InlineData("version", "\"1.2.3-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [InlineData("url", null)]
    [InlineData("url", "5")]
    [InlineData("url", "\"EnviousWispr-1.2.3-Setup.exe\"")]
    [InlineData("url", "\"http://github.com/owner/Setup.exe\"")]
    [InlineData("url", "\"https://evilgithub.com/owner/Setup.exe\"")]
    [InlineData("url", "\"\\uD800\"")]
    [InlineData("size", null)]
    [InlineData("size", "\"1000\"")]
    [InlineData("size", "0")]
    [InlineData("size", "-1")]
    [InlineData("size", "1.5")]
    [InlineData("size", "1073741825")]
    [InlineData("size", "99999999999999999999")]
    [InlineData("sha256", null)]
    [InlineData("sha256", "null")]
    [InlineData("sha256", "\"0123\"")]
    [InlineData("sha256", "\"g123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef0123\"")]
    public void AManifestWithOneBadFieldIsNoAnswer(string name, string? value) =>
        Assert.Null(DirectUpdatePolicy.ParseManifest(Manifest(name, value)));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"1.2.3\"")]
    [InlineData("{\"version\":\"1.2.3\"")]
    public void SomethingElseThanAManifestIsNoAnswer(string body) =>
        Assert.Null(DirectUpdatePolicy.ParseManifest(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void TheLargestSetupAllowedIsOneGigabyte() =>
        Assert.Equal(1_073_741_824L, DirectUpdatePolicy.ParseManifest(Manifest("size", "1073741824"))?.Size);

    [Theory]
    [InlineData("https://enviouswispr.com/windows/update.json", true)]
    [InlineData("https://github.com/owner/repo", true)]
    [InlineData("https://GitHub.com/owner/repo", true)]
    [InlineData("https://objects.githubusercontent.com/file", true)]
    [InlineData("https://release-assets.githubusercontent.com/file", true)]
    [InlineData("http://github.com/owner/repo", false)]
    [InlineData("http://enviouswispr.com/windows/update.json", false)]
    [InlineData("https://evilgithub.com/file", false)]
    [InlineData("https://g\u0456thub.com/file", false)]
    [InlineData("https://github.com.evil.com/file", false)]
    [InlineData("https://github.com@evil.com/file", false)]
    [InlineData("https://evil.com/github.com", false)]
    [InlineData("https://githubusercontent.com.evil.com/file", false)]
    [InlineData("https://evilgithubusercontent.com/file", false)]
    [InlineData("https://githubusercontent.com/file", false)]
    [InlineData("https://enviouswispr.com.evil.com/file", false)]
    [InlineData("https://evilenviouswispr.com/file", false)]
    [InlineData("https://test.example/file", false)]
    [InlineData("ftp://github.com/file", false)]
    [InlineData("file://github.com/file", false)]
    public void OnlyTheKnownHostsAreAsked(string address, bool allowed) =>
        Assert.Equal(allowed, DirectUpdatePolicy.IsAllowedAddress(new Uri(address)));

    [Fact]
    public void ATestAddressAddsItsOwnHostAndNoOther()
    {
        Assert.True(DirectUpdatePolicy.IsAllowedAddress(new Uri("https://test.example/file"), "test.example"));
        Assert.False(DirectUpdatePolicy.IsAllowedAddress(new Uri("http://test.example/file"), "test.example"));
        Assert.False(DirectUpdatePolicy.IsAllowedAddress(new Uri("https://evil.test.example/file"), "test.example"));
        Assert.False(DirectUpdatePolicy.IsAllowedAddress(null, "test.example"));

        Assert.Equal(new Uri("https://enviouswispr.com/windows/update.json"), DirectUpdatePolicy.ResolveManifestAddress(null));
        Assert.Equal(DirectUpdatePolicy.DefaultManifestAddress, DirectUpdatePolicy.ResolveManifestAddress("  "));
        Assert.Equal(new Uri("https://test.example/u.json"), DirectUpdatePolicy.ResolveManifestAddress("https://test.example/u.json"));
        Assert.Null(DirectUpdatePolicy.ResolveManifestAddress("http://test.example/u.json"));
        Assert.Null(DirectUpdatePolicy.ResolveManifestAddress("update.json"));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", UpdateOperationStatus.UpdateAvailable)]
    [InlineData("1.0.9", "1.0.10", UpdateOperationStatus.UpdateAvailable)]
    [InlineData("1.0.0", "1.0.0", UpdateOperationStatus.NoUpdate)]
    [InlineData("1.0.1", "1.0.0", UpdateOperationStatus.NoUpdate)]
    [InlineData("1.0.0", "1.0.1-beta.1", UpdateOperationStatus.NoUpdate)]
    [InlineData("1.0.0-beta.1", "1.0.0-beta.2", UpdateOperationStatus.UpdateAvailable)]
    [InlineData("1.0.0-beta.1", "1.0.0", UpdateOperationStatus.UpdateAvailable)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.1", UpdateOperationStatus.NoUpdate)]
    [InlineData("1.0.0", "1.0.0-beta.1", UpdateOperationStatus.NoUpdate)]
    [InlineData("not a version", "1.0.0", UpdateOperationStatus.Failed)]
    [InlineData(null, "1.0.0", UpdateOperationStatus.Failed)]
    public void OnlyANewerVersionIsOfferedAndAPrereleaseOnlyToAPrerelease(
        string? installed,
        string offered,
        UpdateOperationStatus expected)
    {
        var result = DirectUpdatePolicy.Decide(installed, Offer(offered));

        Assert.Equal(expected, result.Status);
        Assert.Equal(
            expected switch
            {
                UpdateOperationStatus.UpdateAvailable => offered,
                UpdateOperationStatus.NoUpdate => installed,
                _ => null,
            },
            result.Version);
    }

    [Theory]
    [InlineData("1.2.3", "EnviousWispr-1.2.3-Setup.exe")]
    [InlineData(" v1.2.3+abc/../def ", "EnviousWispr-1.2.3-Setup.exe")]
    [InlineData("1.2.3-beta.1", "EnviousWispr-1.2.3-beta.1-Setup.exe")]
    public void AFileNameComesOnlyFromTheParsedVersion(string version, string expected)
    {
        var name = DirectUpdatePolicy.SetupFileName(Version(version));

        Assert.Equal(expected, name);
        Assert.Equal(name, Path.GetFileName(name));
        Assert.Equal(-1, name.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    [Theory]
    [InlineData("EnviousWispr-1.1.0-Setup.exe", true)]
    [InlineData("EnviousWispr-1.2.0-Setup.exe", true)]
    [InlineData("EnviousWispr-1.2.0-beta.1-Setup.exe", true)]
    [InlineData("EnviousWispr-1.3.0-Setup.exe", false)]
    [InlineData("EnviousWispr-1.3.0-Setup.exe.part", true)]
    [InlineData("EnviousWispr-1.3.0-Setup.exe.partial", false)]
    [InlineData("EnviousWispr-1.3.0-Setup.exe.resume.json", false)]
    [InlineData("EnviousWispr-1.2.0-Setup.exe.partial", true)]
    [InlineData("EnviousWispr-1.1.0-Setup.exe.resume.json", true)]
    [InlineData("notes.txt.partial", false)]
    [InlineData("notes.txt.part", false)]
    [InlineData("notes.txt", false)]
    [InlineData("EnviousWispr-Setup.exe", false)]
    [InlineData("EnviousWispr-v1.1.0-Setup.exe", false)]
    [InlineData("EnviousWispr-1.1.0-Setup.exe.bak", false)]
    [InlineData("My-EnviousWispr-1.1.0-Setup.exe", false)]
    [InlineData("EnviousWispr-Update.exe", true)]
    [InlineData("EnviousWispr-Update.nupkg", true)]
    [InlineData("My-EnviousWispr-Update.exe", false)]
    public void OnlyFilesThisFeatureWroteAndNoLongerNeedsAreLeftovers(string fileName, bool leftover) =>
        Assert.Equal(leftover, DirectUpdatePolicy.IsLeftover(fileName, Version("1.2.0")));

    [Fact]
    public void CleaningUpDeletesTheLeftoversAndNothingElse()
    {
        var newer = Write("EnviousWispr-1.3.0-Setup.exe");
        var foreign = Write("notes.txt");
        Write("EnviousWispr-1.2.0-Setup.exe");
        Write("EnviousWispr-1.3.0-Setup.exe.part");

        new DirectUpdateDownloader(_folder).RemoveLeftovers(Version("1.2.0"));

        Assert.Equal(
            Sorted(newer, foreign),
            Sorted(Directory.GetFiles(_folder)));
        new DirectUpdateDownloader(Path.Combine(_folder, "missing")).RemoveLeftovers(Version("1.2.0"));
    }

    [Fact]
    public void ThePackageAndTheUpdaterComeOutOfSetupOrNothingStays()
    {
        var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("lib/app/Squirrel.exe").Open())
        {
            entry.Write("updater"u8);
        }

        var package = memory.ToArray();
        var packagePath = Path.Combine(_folder, DirectUpdatePolicy.PackageFileName);
        var updaterPath = Path.Combine(_folder, DirectUpdatePolicy.UpdaterFileName);
        const string Marker = "94F0B17B6893E02937EB34EF53AAE7D42B54F5707EF5D6F57854983E5E94ED7D";
        bool Unpack(long start, long length, string marker = Marker) => SetupPackage.TryUnpack(
            new MemoryStream([1, 2, 3, .. BitConverter.GetBytes(start), .. BitConverter.GetBytes(length), .. Convert.FromHexString(marker), .. package, 9]),
            packagePath,
            updaterPath);

        Assert.True(Unpack(51, package.Length));
        Assert.Equal(package, File.ReadAllBytes(packagePath));
        Assert.Equal("updater", File.ReadAllText(updaterPath));

        Assert.False(Unpack(51, package.Length, Marker.Replace('9', '8')));
        Assert.False(Unpack(0, 0));
        Assert.False(Unpack(51, package.Length + 2));
        Assert.False(Unpack(50, package.Length));
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Equal(
            ["--rootDir", @"C:\a b\installed", "apply", "--waitPid", "4120", "--package", @"C:\c\u.nupkg", "--", "--updating-from=1.2.2"],
            DirectUpdatePolicy.ApplyArguments(@"C:\a b\installed", @"C:\c\u.nupkg", 4120, "1.2.2"));
        Assert.Equal(
            ["--rootDir", @"C:\a b\installed", "apply", "--silent", "--waitPid", "4120", "--package", @"C:\c\u.nupkg", "--", "--updating-from=1.2.2", "--in-background"],
            DirectUpdatePolicy.ApplyArguments(@"C:\a b\installed", @"C:\c\u.nupkg", 4120, "1.2.2", inBackground: true));
    }

    [Theory]
    [InlineData("1.2.2", true)]
    [InlineData("1.2.3", false)]
    [InlineData("1.2.2-beta.1", false)]
    public void OnlyTheVersionThatAskedForTheUpdateSaysThatItDidNotInstall(string running, bool says)
    {
        string[] arguments = ["EnviousWispr.App.exe", DirectUpdatePolicy.UpdatingFromArgument("1.2.2")];

        Assert.Equal(says, DirectUpdatePolicy.UpdateDidNotInstall(arguments, running));
        Assert.False(DirectUpdatePolicy.UpdateDidNotInstall(["EnviousWispr.App.exe"], running));
        Assert.Null(MediaFileHandoffPolicy.ExtractLaunchTarget(arguments[1..]));
    }

    [Theory]
    [InlineData("1.3.6.1.4.1.311.97.442094287.370325647.157228167.873663346", true)]
    [InlineData("1.3.6.1.4.1.311.97.442094287.370325647.157228167.8736633461", false)]
    [InlineData("1.3.6.1.4.1.311.97.442094287.370325647.157228167.873663346.1", false)]
    [InlineData("1.3.6.1.4.1.311.97.442094287.370325647.157228167", false)]
    [InlineData("1.3.6.1.4.1.311.97.1.0", false)]
    [InlineData("1.3.6.1.5.5.7.3.3", false)]
    [InlineData("", false)]
    public void ThePublisherIdMustMatchWhole(string usage, bool ours)
    {
        Assert.Equal(ours, DirectUpdatePolicy.IsOurPublisher(Enumerable.Repeat(usage, 1)));
        Assert.False(DirectUpdatePolicy.IsOurPublisher(Enumerable.Empty<string>()));
    }

    [Theory]
    [InlineData("1.2.3", "1.2.3", "1.2.2", true)]
    [InlineData("1.2.3.0", "1.2.3", "1.2.2", true)]
    [InlineData("1.2.3+abcdef", "1.2.3", "1.2.2", true)]
    [InlineData("1.2.2", "1.2.3", "1.2.1", false)]
    [InlineData("1.2.4", "1.2.3", "1.2.2", false)]
    [InlineData("1.2.3-beta.1", "1.2.3", "1.2.2", false)]
    [InlineData("1.2.3", "1.2.3", "1.2.3", false)]
    [InlineData("1.2.3", "1.2.3", "1.3.0", false)]
    [InlineData("", "1.2.3", "1.2.2", false)]
    [InlineData(null, "1.2.3", "1.2.2", false)]
    public void ASignedFileMustBeTheOfferedVersionAndNewerThanThisCopy(
        string? productVersion,
        string offered,
        string running,
        bool accepted) =>
        Assert.Equal(accepted, DirectUpdatePolicy.IsOfferedVersion(productVersion, Version(offered), Version(running)));

    [Fact]
    public async Task ACheckAsksOneAddressAndSendsNothingAboutThisCopy()
    {
        var network = new FakeNetwork(_ => Ok(Manifest()));

        var offer = await Downloader(network).ReadOfferAsync();

        Assert.Equal("1.2.3", offer?.Version.ToDisplayString());
        var request = Assert.Single(network.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("https://enviouswispr.com/windows/update.json"), request.RequestUri);
        Assert.Null(request.Content);
        Assert.Equal("User-Agent: EnviousWispr", request.Headers.ToString().Trim());
    }

    [Fact]
    public async Task ATestAddressIsAskedInsteadAndMayServeTheFileToo()
    {
        var network = new FakeNetwork(_ => Ok(Manifest("url", "\"https://test.example/Setup.exe\"")));

        Assert.NotNull(await Downloader(network, "https://test.example/u.json").ReadOfferAsync());
        Assert.Equal(new Uri("https://test.example/u.json"), Assert.Single(network.Requests).RequestUri);
        Assert.Null(await Downloader(network).ReadOfferAsync());

        var unused = new FakeNetwork(_ => Ok(Manifest()));
        Assert.Null(await Downloader(unused, "http://test.example/u.json").ReadOfferAsync());
        Assert.Empty(unused.Requests);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task AtMostFiveRedirectsAreFollowed(int redirects, bool answered)
    {
        var left = redirects;
        var network = new FakeNetwork(_ => left-- > 0 ? Redirect("https://github.com/next") : Ok(Manifest()));

        Assert.Equal(answered, await Downloader(network).ReadOfferAsync() is not null);
        Assert.Equal(6, network.Requests.Count);
    }

    [Theory]
    [InlineData("https://evilgithub.com/u.json")]
    [InlineData("https://githubusercontent.com.evil.com/u.json")]
    [InlineData("http://github.com/u.json")]
    [InlineData("//evil.com/u.json")]
    public async Task ARedirectToAnotherHostOrToPlainHttpIsNeverAsked(string location)
    {
        var network = new FakeNetwork(_ => Redirect(location));

        Assert.Null(await Downloader(network).ReadOfferAsync());
        Assert.Single(network.Requests);
        network.Requests.Clear();
        Assert.Null(await Downloader(network).DownloadAsync(Offer("1.2.3")));
        Assert.Single(network.Requests);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task ARelativeRedirectStaysOnItsHost()
    {
        var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == "/moved.json"
            ? Ok(Manifest())
            : Redirect("/moved.json"));

        Assert.NotNull(await Downloader(network).ReadOfferAsync());
        Assert.Equal(new Uri("https://enviouswispr.com/moved.json"), network.Requests[^1].RequestUri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManifestLongerThan64KilobytesIsNoAnswer(bool lengthAnnounced)
    {
        var padded = Manifest().Concat(Enumerable.Repeat((byte)' ', 64 * 1024)).ToArray();
        var network = new FakeNetwork(_ => lengthAnnounced ? Ok(padded) : OkWithoutLength(padded));

        Assert.Null(await Downloader(network).ReadOfferAsync());

        var fits = Manifest().Concat(Enumerable.Repeat((byte)' ', 1024)).ToArray();
        Assert.NotNull(await Downloader(new FakeNetwork(_ => OkWithoutLength(fits))).ReadOfferAsync());
    }

    [Fact]
    public async Task ACheckThatFailsOrTakesTooLongIsNoAnswer()
    {
        Assert.Null(await Downloader(new FakeNetwork(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).ReadOfferAsync());
        Assert.Null(await Downloader(new FakeNetwork(_ => new HttpResponseMessage(HttpStatusCode.NoContent))).ReadOfferAsync());
        Assert.Null(await Downloader(new FakeNetwork(_ => throw new HttpRequestException("no network"))).ReadOfferAsync());
        Assert.Null(await Downloader(new SilentNetwork(), limit: ShortLimit).ReadOfferAsync());
        Assert.Null(await Downloader(new FakeNetwork(_ => Stalling(Manifest())), limit: ShortLimit).ReadOfferAsync());

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Downloader(new SilentNetwork()).ReadOfferAsync(cancelled.Token));
    }

    [Fact]
    public async Task ADownloadIsWrittenWholeUnderItsVersionAndUsedAgain()
    {
        var folder = Path.Combine(_folder, "updates");
        var network = new FakeNetwork(_ => OkWithoutLength(SetupBytes));
        var downloader = new DirectUpdateDownloader(folder, messageHandler: network);

        var path = await downloader.DownloadAsync(Offer("1.2.3"));

        Assert.Equal(Path.Combine(folder, "EnviousWispr-1.2.3-Setup.exe"), path);
        Assert.Equal(SetupBytes, await File.ReadAllBytesAsync(path!));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));

        Assert.Equal(path, await downloader.DownloadAsync(Offer("1.2.3")));
        Assert.Single(network.Requests);

        await File.WriteAllTextAsync(path!, "cut");
        Assert.Equal(path, await downloader.DownloadAsync(Offer("1.2.3")));
        Assert.Equal(SetupBytes, await File.ReadAllBytesAsync(path!));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    [InlineData(1, true)]
    public async Task ADownloadOfAnotherLengthNeverGetsTheFinalName(int difference, bool lengthAnnounced)
    {
        var network = new FakeNetwork(_ => lengthAnnounced ? Ok(SetupBytes) : OkWithoutLength(SetupBytes));

        Assert.Null(await Downloader(network).DownloadAsync(Offer("1.2.3", SetupBytes.Length + difference)));

        // One byte more than offered is refused before anything is written; a body that ends early stays to go on from.
        Assert.Equal(difference < 0 ? [] : Unfinished(), Sorted(Directory.GetFiles(_folder)));
    }

    [Fact]
    public async Task ADownloadThatFailsStallsOrIsCancelledNeverGetsTheFinalName()
    {
        Assert.Null(await Downloader(new SilentNetwork(), limit: ShortLimit).DownloadAsync(Offer("1.2.3")));
        Assert.Null(await Downloader(new FakeNetwork(_ => throw new HttpRequestException("no network"))).DownloadAsync(Offer("1.2.3")));
        Assert.Empty(Directory.GetFiles(_folder));

        Assert.Null(await Downloader(new FakeNetwork(_ => Stalling(SetupBytes)), limit: ShortLimit)
            .DownloadAsync(Offer("1.2.3", SetupBytes.Length + 1)));
        Assert.Equal(Unfinished(), Sorted(Directory.GetFiles(_folder)));

        foreach (var path in Directory.GetFiles(_folder))
        {
            File.Delete(path);
        }

        // Cancelled once the bytes are written and the line has gone quiet, so what stays is known.
        using var leaving = new CancellationTokenSource();
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = Downloader(new FakeNetwork(_ => Stalling(SetupBytes, () => quiet.TrySetResult())))
            .DownloadAsync(Offer("1.2.3", SetupBytes.Length + 1), leaving.Token);
        await quiet.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(Unfinished(), Sorted(Directory.GetFiles(_folder)));
        Assert.Equal(SetupBytes, await File.ReadAllBytesAsync(Unfinished()[0]));
    }

    [Fact]
    public void AnUnsignedFileIsRefusedAndDeleted()
    {
        var program = CopyHere(typeof(DirectUpdateTests).Assembly.Location);
        var text = Write("EnviousWispr-1.2.3-Setup.exe");

        Assert.Equal(SetupVerdict.NotTrusted, VerdictOn(program));
        Assert.Equal(SetupVerdict.NotTrusted, VerdictOn(text));
        AssertRefusedAndDeleted(program);
        AssertRefusedAndDeleted(text);
        AssertRefusedAndDeleted(Path.Combine(_folder, "missing.exe"));
    }

    /// <summary>The runtime this test runs on carries Microsoft's own signature inside the file, so it is on every machine that runs this.</summary>
    [Fact]
    public void AFileSignedByAnotherPublisherIsRefusedAndDeleted()
    {
        var signedByMicrosoft = CopyHere(typeof(object).Assembly.Location);

        // This verdict is only reached when Windows trusted the signature and handed over the signer's certificate.
        Assert.Equal(SetupVerdict.OtherPublisher, VerdictOn(signedByMicrosoft));
        AssertRefusedAndDeleted(signedByMicrosoft);
    }

    [Fact]
    public void ASignedFileThatWasChangedIsNotTrusted()
    {
        var changed = CopyHere(typeof(object).Assembly.Location);
        var bytes = File.ReadAllBytes(changed);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(changed, bytes);

        Assert.Equal(SetupVerdict.NotTrusted, VerdictOn(changed));
        AssertRefusedAndDeleted(changed);
    }

    [Theory]
    [InlineData(unchecked((int)0x80092012), true)]
    [InlineData(unchecked((int)0x80092013), true)]
    [InlineData(unchecked((int)0x800B010E), true)]
    [InlineData(unchecked((int)0x80092010), false)]
    [InlineData(unchecked((int)0x800B010C), false)]
    [InlineData(unchecked((int)0x800B0100), false)]
    [InlineData(unchecked((int)0x800B0109), false)]
    [InlineData(unchecked((int)0x80096010), false)]
    [InlineData(0, false)]
    public void OnlyAnUnansweredRevocationQuestionIsAskedAgainWithoutIt(int answer, bool unanswered) =>
        Assert.Equal(unanswered, SignedSetupVerifier.RevocationWasNotAnswered(answer));

    [Fact]
    public void AFileBeingVerifiedCannotBeSwapped()
    {
        var path = Write("EnviousWispr-1.2.3-Setup.exe");
        var other = Write("other.exe", "something else");
        using (SignedSetupVerifier.OpenUnchangeable(path))
        {
            Assert.NotNull(Record.Exception(() => File.WriteAllText(path, "something else")));
            Assert.NotNull(Record.Exception(() => File.Delete(path)));
            Assert.NotNull(Record.Exception(() => File.Move(path, path + ".old")));
            Assert.NotNull(Record.Exception(() => File.Move(other, path, overwrite: true)));
            Assert.Equal(SetupBytes, File.ReadAllBytes(path));
        }

        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ADirectCopyNeverReadsTheWordStoreInAnyStatus()
    {
        const InstallOrigin Direct = InstallOrigin.DirectDownload;
        var texts = new List<string>
        {
            UpdateSourcePresentation.InstalledSentence(Direct, "1.2.2"),
            UpdateSourcePresentation.DirectDownloadSourceText,
            UpdateSourcePresentation.DirectCheckHelpText,
            UpdateSourcePresentation.DirectInstallHelpText,
            UpdateSourcePresentation.DirectVerifyingText,
            UpdateSourcePresentation.DirectDownloadingTitle,
            UpdateSourcePresentation.DirectHandOverTitle,
            UpdateSourcePresentation.DirectNotInstalledTitle,
            UpdateSourcePresentation.DirectNotInstalledText,
            UpdateSourcePresentation.CheckingText(Direct),
            UpdateSourcePresentation.InstallingText(Direct, "1.2.3"),
        };
        foreach (var status in Enum.GetValues<UpdateOperationStatus>())
        {
            texts.Add(Status(Direct, status));
            if (UpdateSourcePresentation.OutcomeNotice(Direct, status) is { } notice)
            {
                texts.Add(notice.Title);
                texts.Add(notice.Message);
            }

            if (UpdateUrgencyPolicy.ResolveBusyMessage(status) is { } busy)
            {
                texts.Add(busy);
            }
        }

        foreach (var text in texts)
        {
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("Store", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(EmDash, text, StringComparison.Ordinal);
            Assert.DoesNotContain(EnDash, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AStoreCopyStillSaysWhatItSaidBefore()
    {
        const InstallOrigin Store = InstallOrigin.MicrosoftStore;
        Assert.Equal("Version 1.2.2 is installed from the Microsoft Store.", UpdateSourcePresentation.InstalledSentence(Store, "1.2.2"));
        Assert.Equal("Checking the Microsoft Store for updates\u2026", UpdateSourcePresentation.CheckingText(Store));
        Assert.Equal("Asking the Microsoft Store to install the update\u2026", UpdateSourcePresentation.InstallingText(Store, "1.2.3"));
        Assert.Equal(
            "The Microsoft Store installed the update. EnviousWispr closes now; open it again from the Start menu.",
            Status(Store, UpdateOperationStatus.Installing));
        Assert.Equal(
            "The Microsoft Store could not finish that. Your current version is unchanged. Try again later.",
            Status(Store, UpdateOperationStatus.Failed));
        foreach (var status in Enum.GetValues<UpdateOperationStatus>())
        {
            var result = new UpdateOperationResult(status, "1.2.3");
            Assert.Equal(
                UpdateUrgencyPolicy.BuildSettingsUpdateStatusText(result, "1.2.2"),
                UpdateSourcePresentation.StatusText(Store, result, "1.2.2"));
            Assert.Equal(
                UpdateUrgencyPolicy.ResolveBannerOutcomeNotice(status, isStoreInstalled: true),
                UpdateSourcePresentation.OutcomeNotice(Store, status));
        }
    }

    [Theory]
    [InlineData(UpdateOperationStatus.DownloadFailed)]
    [InlineData(UpdateOperationStatus.Unverified)]
    [InlineData(UpdateOperationStatus.NotInstalled)]
    public void TheBannerIsHiddenAfterAnInstallThatDidNotHappen(UpdateOperationStatus status) =>
        Assert.False(UpdateUrgencyPolicy.Evaluate(
            updateOffered: true,
            currentVersion: "1.2.2",
            targetVersion: "1.2.3",
            dismissedVersionKey: null,
            latestStatus: status,
            installInProgress: false).ShouldShowBanner);

    [Fact]
    public void OnlyADirectDownloadUpdatesFromTheWebsite()
    {
        Assert.True(InstallOrigin.DirectDownload.UpdatesFromWebsite());
        Assert.False(InstallOrigin.MicrosoftStore.UpdatesFromWebsite());
        Assert.False(InstallOrigin.Development.UpdatesFromWebsite());
        Assert.True(InstallOrigin.DirectDownload.CanUpdate());
        Assert.True(InstallOrigin.MicrosoftStore.CanUpdate());
        Assert.False(InstallOrigin.Development.CanUpdate());

        // The one place that makes the direct service asks for the origin first, and hands back the Store service otherwise.
        var makers = Directory.GetFiles(AppFolder(), "*.cs", SearchOption.TopDirectoryOnly)
            .Where(path => File.ReadAllText(path).Contains("new DirectUpdateService(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Equal("App.DirectUpdate.cs", Assert.Single(makers));
        AssertInOrder(
            AppSource("App.DirectUpdate.cs"),
            "if (!_installOrigin.UpdatesFromWebsite())",
            "return store;",
            "new DirectUpdateService(");

        // A development copy keeps the Store service, which answers before it asks the Store anything.
        AssertInOrder(
            AppSource("StoreUpdateService.cs"),
            "Task<UpdateOperationResult> CheckAsync(",
            "if (!IsStoreInstalled)",
            "UpdateOperationStatus.NotPackaged",
            "Context().GetAppAndOptionalStorePackageUpdatesAsync()");
        AssertInOrder(
            AppSource("App.TrayAndLifecycle.cs"),
            "Task CheckForStoreUpdatesAtLaunchAsync()",
            "!_installOrigin.CanUpdate()",
            "RunCoalescedStoreUpdateCheckAsync()");
    }

    [Fact]
    public void TheStoresIdleInstallNeverRunsInADirectCopy()
    {
        // A direct copy installs by itself only when its own switch is on, by QuietUpdatePolicy and never by the Store's rule.
        var service = AppSource("DirectUpdateService.cs");
        Assert.Contains("public bool IsStoreInstalled => false;", service, StringComparison.Ordinal);
        Assert.Contains("public bool CanSilentlyInstallUpdates() => false;", service, StringComparison.Ordinal);
        Assert.True(AutoApplies(isStoreInstalled: true));
        Assert.False(AutoApplies(isStoreInstalled: false));

        static bool AutoApplies(bool isStoreInstalled) => IdleUpdatePolicy.ShouldAutoApply(
            isStoreInstalled,
            autoInstallEnabled: true,
            updateAvailable: true,
            availableVersion: "1.2.3",
            suppressedVersionKey: null,
            isExitRequested: false,
            isDisposed: false,
            hasInFlightInstall: false,
            isMeetingRecording: false);
    }

    [Fact]
    public void TheButtonInstallsTheVersionTheScreenShows()
    {
        // A check that ends during a download is not shown, so only the branch that shows an answer may change the offer.
        var service = AppSource("DirectUpdateService.cs");
        var check = service[
            service.IndexOf("Task<UpdateOperationResult> CheckAsync(", StringComparison.Ordinal)..
            service.IndexOf("public void AcceptCheck()", StringComparison.Ordinal)];
        Assert.DoesNotContain("_offer = ", check, StringComparison.Ordinal);

        // A finished download belongs to one offer: another one, or none, drops it.
        AssertInOrder(
            service,
            "public void AcceptCheck()",
            "_offer = _found;",
            "if (_downloaded?.Offer != _offer)",
            "_downloaded = null;");
        AssertInOrder(
            AppSource("App.TrayAndLifecycle.cs"),
            "Task<UpdateOperationResult> ExecuteStoreUpdateCheckAsync()",
            "if (!Leaving && ShowsUpdateCheck(result))",
            "_directUpdate?.AcceptCheck();",
            "ApplyStoreUpdateResult(result);",
            "_window?.SetUpdateStatus(result);");
    }

    [Fact]
    public void TheDownloadHoldsNoSessionAndTheUpdaterStartsAfterTheExit()
    {
        // Neither the pressed download nor the quiet one takes the session, and a quiet install takes it only to leave.
        Assert.DoesNotContain("TryHold", AppSource("App.DirectUpdate.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("TryHold", AppSource("DirectUpdateService.cs"), StringComparison.Ordinal);
        AssertInOrder(
            AppSource("App.QuietUpdate.cs"),
            "Task DownloadQuietlyAsync(",
            "PrepareQuietInstallAsync(stop)",
            "TryHoldForQuietInstall() is not { } hold",
            "FinishStoreUpdateInstallAndExitAsync(",
            "TryHold(SessionHolder.UpdateApply)");
        var lifecycle = AppSource("App.TrayAndLifecycle.cs");
        AssertInOrder(
            lifecycle,
            "async void OnUpdateApplyRequested()",
            "DownloadDirectUpdateAsync()",
            "ExecuteStoreUpdateInstallAsync(isAutomatic: false)");
        AssertInOrder(
            lifecycle,
            "Volatile.Write(ref _updateInstallHold, hold);",
            "ShowDirectVerification();",
            "MayLeaveFileWordsAsync()",
            "RequestInstallAsync(silentOnly: isAutomatic)");
        AssertInOrder(
            lifecycle,
            "Task FinishStoreUpdateInstallAndExitAsync(bool relaunchAfterExit)",
            "await PrepareForExitAsync()",
            "HandOverToUpdater();",
            "Exit();");
    }

    private static string Status(InstallOrigin origin, UpdateOperationStatus status) =>
        UpdateSourcePresentation.StatusText(origin, new UpdateOperationResult(status, "1.2.3"), "1.2.2");

    private static UpdateVersion Version(string text)
    {
        Assert.True(UpdateUrgencyPolicy.TryParseVersion(text, out var version), text);
        return version;
    }

    private static DirectUpdateOffer Offer(string version, long? size = null) =>
        new(Version(version), new Uri(SetupAddress), size ?? SetupBytes.Length, Convert.ToHexString(SHA256.HashData(SetupBytes)));

    /// <summary>A good manifest, with one field replaced by other JSON text or, for null, left out.</summary>
    private static byte[] Manifest(string? changed = null, string? value = null)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["version"] = "\"1.2.3\"",
            ["url"] = "\"" + SetupAddress + "\"",
            ["size"] = "1000",
            ["sha256"] = "\"" + GoodSha256 + "\"",
        };
        if (changed is not null)
        {
            fields[changed] = value;
        }

        return Encoding.UTF8.GetBytes(
            "{" + string.Join(",", fields.Where(field => field.Value is not null).Select(field => "\"" + field.Key + "\":" + field.Value)) + "}");
    }

    /// <param name="network">What answers.</param>
    /// <param name="testAddress">The address of update.json, for a test address.</param>
    /// <param name="limit">Given only where the answer never comes or never ends; the real limits otherwise, so a slow machine fails nothing.</param>
    private DirectUpdateDownloader Downloader(HttpMessageHandler network, string? testAddress = null, TimeSpan? limit = null) =>
        new(
            _folder,
            new ModelDeliveryOptions(
                RequestTimeout: limit ?? DirectUpdatePolicy.StallLimit,
                RetryDelay: _ => TimeSpan.Zero,
                LostLinePatience: TimeSpan.Zero),
            testAddress,
            network,
            limit);

    /// <summary>What stays of a download that did not finish: the bytes, and the note that lets them go on.</summary>
    private string[] Unfinished()
    {
        var setup = Path.Combine(_folder, "EnviousWispr-1.2.3-Setup.exe");
        return [setup + DirectUpdatePolicy.PartialSuffix, setup + DirectUpdatePolicy.ResumeSuffix];
    }

    private static HttpResponseMessage Ok(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage OkWithoutLength(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new OneWayStream(body, stalls: false)) };

    private static HttpResponseMessage Stalling(byte[] body, Action? wentQuiet = null) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new OneWayStream(body, stalls: true, wentQuiet)) };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static SetupVerdict VerdictOn(string path)
    {
        using var setup = SignedSetupVerifier.OpenUnchangeable(path);
        return SignedSetupVerifier.Verify(setup, Version("1.2.3"), Version("1.2.2"));
    }

    private static void AssertRefusedAndDeleted(string path)
    {
        Assert.Null(SignedSetupVerifier.OpenIfOurs(path, Version("1.2.3"), Version("1.2.2")));
        Assert.False(File.Exists(path));
    }

    private static string[] Sorted(params string[] paths) => paths.Order(StringComparer.Ordinal).ToArray();

    private string Write(string name, string? text = null)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, text is null ? SetupBytes : Encoding.ASCII.GetBytes(text));
        return path;
    }

    private string CopyHere(string source)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(source, path);
        File.SetAttributes(path, FileAttributes.Normal);
        return path;
    }

    private static void AssertInOrder(string source, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var found = source.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"'{part}' is missing, or not after the part before it.");
            at = found + part.Length;
        }
    }

    private static string AppSource(string fileName) => File.ReadAllText(Path.Combine(AppFolder(), fileName));

    private static string AppFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App");
    }

    private sealed class FakeNetwork(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    /// <summary>Never answers, and honours the caller's token.</summary>
    private sealed class SilentNetwork : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>A body whose length nobody announces; it ends, or brings nothing more and never ends.</summary>
    private sealed class OneWayStream(byte[] bytes, bool stalls, Action? wentQuiet = null) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0 && stalls)
            {
                wentQuiet?.Invoke();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read;
        }
    }
}
