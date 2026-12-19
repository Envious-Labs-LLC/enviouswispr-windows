using System.ComponentModel;
using System.Runtime.InteropServices;

namespace EnviousWispr.Services.Reliability;

/// <summary>
/// Wraps Windows DPAPI (<c>CryptProtectData</c> / <c>CryptUnprotectData</c>) without adding a
/// separate <c>ProtectedData</c> package dependency and zeroes all unmanaged plaintext and output
/// staging buffers before releasing them.
/// </summary>
internal static class WindowsDataProtection
{
    private const uint CryptProtectUiForbidden = 0x1;

    internal static byte[] Protect(
        byte[] plaintext,
        byte[] optionalEntropy,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(optionalEntropy);
        return Transform(plaintext, optionalEntropy, description, protect: true);
    }

    internal static byte[] Unprotect(
        byte[] ciphertext,
        byte[] optionalEntropy)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(optionalEntropy);
        return Transform(ciphertext, optionalEntropy, description: null, protect: false);
    }

    private static byte[] Transform(
        byte[] input,
        byte[] optionalEntropy,
        string? description,
        bool protect)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        var entropyPointer = Marshal.AllocHGlobal(optionalEntropy.Length);
        var output = default(DataBlob);
        IntPtr outputDescription = IntPtr.Zero;
        try
        {
            Marshal.Copy(input, 0, inputPointer, input.Length);
            Marshal.Copy(optionalEntropy, 0, entropyPointer, optionalEntropy.Length);
            var inputBlob = new DataBlob(input.Length, inputPointer);
            var entropyBlob = new DataBlob(optionalEntropy.Length, entropyPointer);
            var succeeded = protect
                ? CryptProtectData(
                    ref inputBlob,
                    description,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out output)
                : CryptUnprotectData(
                    ref inputBlob,
                    out outputDescription,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out output);
            if (!succeeded || output.Data == IntPtr.Zero || output.Length <= 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows data protection failed.");
            }

            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        finally
        {
            ZeroNativeBuffer(inputPointer, input.Length);
            ZeroNativeBuffer(entropyPointer, optionalEntropy.Length);
            Marshal.FreeHGlobal(inputPointer);
            Marshal.FreeHGlobal(entropyPointer);
            if (output.Data != IntPtr.Zero)
            {
                ZeroNativeBuffer(output.Data, output.Length);
                LocalFree(output.Data);
            }

            if (outputDescription != IntPtr.Zero)
            {
                LocalFree(outputDescription);
            }
        }
    }

    private static void ZeroNativeBuffer(IntPtr pointer, int length)
    {
        for (var index = 0; index < length; index++)
        {
            Marshal.WriteByte(pointer, index, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob(int length, IntPtr data)
    {
        public int Length = length;

        public IntPtr Data = data;
    }

    [DllImport("Crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        uint flags,
        out DataBlob dataOut);

    [DllImport("Crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        out IntPtr description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        uint flags,
        out DataBlob dataOut);

    [DllImport("Kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
