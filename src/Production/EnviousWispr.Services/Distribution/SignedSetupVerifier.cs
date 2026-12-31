using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EnviousWispr.Core.Distribution;

namespace EnviousWispr.Services.Distribution;

/// <summary>What the check of a downloaded Setup came to.</summary>
internal enum SetupVerdict
{
    /// <summary>Signed by us, and the offered version.</summary>
    Ours,

    /// <summary>Not signed, changed after it was signed, signed with a revoked certificate, or not trusted by Windows.</summary>
    NotTrusted,

    /// <summary>Trusted by Windows, but signed by someone else.</summary>
    OtherPublisher,

    /// <summary>Ours, but not the offered version, or not newer than this copy.</summary>
    OtherVersion,
}

/// <summary>Decides whether a downloaded Setup is ours, and keeps it unchanged until its package is out. Ref: #42.</summary>
/// <remarks>
/// ONE OPEN FILE FROM THE CHECK TO THE UNPACKING. The file is opened once, sharing neither write nor delete, and Windows
/// verifies that same open file. Until the caller lets go of it nobody can change, rename or replace what was verified.
///
/// THE PUBLISHER IS READ FROM THE CERTIFICATE THAT WINDOWS VERIFIED, not from one read out of the file separately: a
/// file can carry more certificates than the one its signature was checked against.
/// </remarks>
public static class SignedSetupVerifier
{
    private const uint NoUserInterface = 2;
    private const uint RevocationNone = 0;
    private const uint RevocationWholeChain = 1;
    private const uint FileChoice = 1;
    private const uint StateVerify = 1;
    private const uint StateClose = 2;
    private const uint ProviderRevocationNone = 0x10;
    private const uint ProviderRevocationExcludeRoot = 0x80;

    // The answers that say whether a certificate was revoked could not be asked. Every other error refuses the file.
    private const int NoRevocationCheck = unchecked((int)0x80092012);
    private const int RevocationOffline = unchecked((int)0x80092013);
    private const int RevocationFailure = unchecked((int)0x800B010E);

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    /// <summary>The open file when it is our offered Setup; otherwise null, and the file is deleted.</summary>
    /// <remarks>
    /// Any failure on the way refuses the file. The caller disposes the returned file once the package is out. This can
    /// take several seconds, because Windows may ask over the network whether a certificate was revoked.
    /// </remarks>
    public static FileStream? OpenIfOurs(string path, UpdateVersion offered, UpdateVersion running)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FileStream? setup = null;
        try
        {
            setup = OpenUnchangeable(path);
            if (Verify(setup, offered, running) == SetupVerdict.Ours)
            {
                return setup;
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A file that cannot be opened or read cannot be confirmed as ours.
        }

        setup?.Dispose();
        DirectUpdateDownloader.TryDelete(path);
        return null;
    }

    /// <summary>Opens a file so that nobody can write to it, rename it or delete it until it is closed.</summary>
    /// <remarks>NOT ASYNCHRONOUS: Windows reads from this handle itself, and it reads a plain one.</remarks>
    internal static FileStream OpenUnchangeable(string path) =>
        new(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);

    internal static SetupVerdict Verify(FileStream setup, UpdateVersion offered, UpdateVersion running)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var (answer, signerUsages) = AskWindows(setup, checkRevocation: true);
        if (RevocationWasNotAnswered(answer))
        {
            (answer, signerUsages) = AskWindows(setup, checkRevocation: false);
        }

        if (answer != 0 || signerUsages is null)
        {
            return SetupVerdict.NotTrusted;
        }

        if (!DirectUpdatePolicy.IsOurPublisher(signerUsages))
        {
            return SetupVerdict.OtherPublisher;
        }

        // Read by path, which is still this file: the open handle keeps its name from passing to another.
        return DirectUpdatePolicy.IsOfferedVersion(
            FileVersionInfo.GetVersionInfo(setup.Name).ProductVersion,
            offered,
            running)
            ? SetupVerdict.Ours
            : SetupVerdict.OtherVersion;
    }

    /// <summary>Whether Windows could not find out if a certificate was revoked, which is not the same as a revoked one.</summary>
    internal static bool RevocationWasNotAnswered(int answer) =>
        answer is NoRevocationCheck or RevocationOffline or RevocationFailure;

    /// <summary>Asks Windows about the signature: its answer (0 is trusted), and what the signer's certificate may be used for.</summary>
    private static (int Answer, string[]? SignerUsages) AskWindows(FileStream setup, bool checkRevocation)
    {
        var action = GenericVerifyV2;
        var filePath = IntPtr.Zero;
        var fileInfo = IntPtr.Zero;
        try
        {
            filePath = Marshal.StringToHGlobalUni(setup.Name);
            fileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(
                new WinTrustFileInfo
                {
                    StructureSize = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                    FilePath = filePath,
                    FileHandle = setup.SafeFileHandle.DangerousGetHandle(),
                    KnownSubject = IntPtr.Zero,
                },
                fileInfo,
                fDeleteOld: false);
            var data = new WinTrustData
            {
                StructureSize = (uint)Marshal.SizeOf<WinTrustData>(),
                PolicyCallbackData = IntPtr.Zero,
                SipClientData = IntPtr.Zero,
                UserInterfaceChoice = NoUserInterface,
                RevocationChecks = checkRevocation ? RevocationWholeChain : RevocationNone,
                UnionChoice = FileChoice,
                FileInfo = fileInfo,
                StateAction = StateVerify,
                StateData = IntPtr.Zero,
                UrlReference = IntPtr.Zero,
                ProviderFlags = checkRevocation ? ProviderRevocationExcludeRoot : ProviderRevocationNone,
                UserInterfaceContext = 0,
                SignatureSettings = IntPtr.Zero,
            };
            try
            {
                var answer = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                return (answer, answer == 0 ? ReadSignerUsages(data.StateData) : null);
            }
            finally
            {
                data.StateAction = StateClose;
                _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfo);
            Marshal.FreeHGlobal(filePath);
            GC.KeepAlive(setup);
        }
    }

    /// <summary>The usages in the certificate that Windows verified as the signer's, or null when Windows does not hand it over.</summary>
    private static string[]? ReadSignerUsages(IntPtr stateData)
    {
        var provider = WTHelperProvDataFromStateData(stateData);
        if (provider == IntPtr.Zero)
        {
            return null;
        }

        var signer = WTHelperGetProvSignerFromChain(provider, signerIndex: 0, counterSigner: false, counterSignerIndex: 0);
        if (signer == IntPtr.Zero)
        {
            return null;
        }

        var entry = WTHelperGetProvCertFromChain(signer, certificateIndex: 0);
        if (entry == IntPtr.Zero)
        {
            return null;
        }

        // CRYPT_PROVIDER_CERT starts with its own size, and the certificate follows at the next pointer.
        var context = Marshal.ReadIntPtr(entry, IntPtr.Size);
        if (context == IntPtr.Zero)
        {
            return null;
        }

        using var certificate = new X509Certificate2(context);
        return certificate.Extensions
            .OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(list => list.EnhancedKeyUsages.Cast<Oid>())
            .Select(usage => usage.Value)
            .OfType<string>()
            .ToArray();
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr providerData,
        uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner,
        uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificateIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint StructureSize;
        public IntPtr FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint StructureSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UserInterfaceChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UserInterfaceContext;
        public IntPtr SignatureSettings;
    }
}
