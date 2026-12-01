namespace Tapti.LabConnector.Updater;

/// <param name="IsTrusted">Windows trusts the file's Authenticode signature (WinVerifyTrust).</param>
/// <param name="SignerThumbprint">SHA-1 thumbprint (upper-case hex) of the signing certificate; null when unsigned.</param>
/// <param name="Problem">Why it is not trusted (null when trusted).</param>
public sealed record PackageSignature(bool IsTrusted, string? SignerThumbprint, string? Problem);

/// <summary>Checks a package's Authenticode signature (real: <see cref="AuthenticodeSignatureVerifier"/>; faked in tests).</summary>
public interface IPackageSignatureVerifier
{
    /// <summary>
    /// Verifies the package through the caller's open handle (held with no write / delete sharing), so the
    /// file that is checked is the file that is then installed.
    /// </summary>
    PackageSignature Verify(FileStream package);
}
