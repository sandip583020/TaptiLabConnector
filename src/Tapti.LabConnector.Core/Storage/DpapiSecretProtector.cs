using System.Security.Cryptography;
using System.Text;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>
/// DPAPI, machine scope: the service (virtual account) and the elevated Settings app on the same
/// PC can both read it; a copy of the file on another PC cannot be decrypted.
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Tapti.LabConnector.v1");

    public byte[] Protect(byte[] data) =>
        ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);

    public byte[] Unprotect(byte[] data) =>
        ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);
}
