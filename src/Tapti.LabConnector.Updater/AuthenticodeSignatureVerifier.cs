using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tapti.LabConnector.Updater;

/// <summary>
/// Authenticode check of an update package: Windows must trust the embedded signature (WinVerifyTrust,
/// generic verify v2, whole-chain revocation check, no UI), and the signer certificate's thumbprint is
/// returned for the caller to compare with the publisher HMS named. An unsigned, tampered, revoked or
/// untrusted file is never reported as trusted.
/// </summary>
public sealed class AuthenticodeSignatureVerifier : IPackageSignatureVerifier
{
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionIgnore = 0;
    private const uint WtdRevocationCheckChainExcludeRoot = 0x80;

    public PackageSignature Verify(FileStream package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var path = package.Name;

        // Verified through the caller's handle: the bytes checked are the bytes msiexec then reads.
        var status = WinVerify(Path.GetFullPath(path), package.SafeFileHandle.DangerousGetHandle());
        if (status != 0)
        {
            return new PackageSignature(false, null, Describe(status));
        }

        try
        {
#pragma warning disable SYSLIB0057 // No loader replacement exists for reading the signer of an Authenticode-signed file.
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return new PackageSignature(true, signer.Thumbprint.ToUpperInvariant(), null);
        }
        catch (CryptographicException ex)
        {
            return new PackageSignature(false, null, $"The signer certificate could not be read: {ex.Message}");
        }
    }

    private static int WinVerify(string path, IntPtr fileHandle)
    {
        var filePath = Marshal.StringToHGlobalUni(path);
        var fileInfo = new WintrustFileInfo
        {
            CbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(),
            PcwszFilePath = filePath,
            HFile = fileHandle,
        };
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);
            var data = new WintrustData
            {
                CbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                DwUIChoice = WtdUiNone,
                FdwRevocationChecks = WtdRevokeWholeChain,
                DwUnionChoice = WtdChoiceFile,
                PFile = fileInfoPtr,
                DwStateAction = WtdStateActionIgnore,
                DwProvFlags = WtdRevocationCheckChainExcludeRoot,
            };
            return NativeMethods.WinVerifyTrust(IntPtr.Zero, GenericVerifyV2, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
            Marshal.FreeHGlobal(filePath);
        }
    }

    private static string Describe(int status) => unchecked((uint)status) switch
    {
        0x800B0100 => "The package is not signed.",
        0x80096010 => "The package was changed after it was signed (signature does not match).",
        0x800B010C => "The signing certificate has been revoked.",
        0x800B0101 => "The signing certificate has expired and the signature has no valid timestamp.",
        0x800B0109 => "The signing certificate does not chain to a trusted root.",
        0x800B0111 => "The signing certificate is explicitly distrusted on this PC.",
        0x80092013 => "The revocation server could not be reached to check the signing certificate; the update is tried again later.",
        0x800B0004 => "Windows does not trust the package's signature.",
        _ => $"Windows does not trust the package's signature (code 0x{unchecked((uint)status):X8}).",
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustFileInfo
    {
        public uint CbStruct;
        public IntPtr PcwszFilePath;
        public IntPtr HFile;
        public IntPtr PgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint CbStruct;
        public IntPtr PPolicyCallbackData;
        public IntPtr PSIPClientData;
        public uint DwUIChoice;
        public uint FdwRevocationChecks;
        public uint DwUnionChoice;
        public IntPtr PFile;
        public uint DwStateAction;
        public IntPtr HWVTStateData;
        public IntPtr PwszURLReference;
        public uint DwProvFlags;
        public uint DwUIContext;
        public IntPtr PSignatureSettings;
    }

    private static class NativeMethods
    {
        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        public static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, ref WintrustData pWVTData);
    }
}
