namespace Tapti.LabConnector.Core.Storage;

/// <summary>Encrypts data at rest on the lab PC (connector key, raw messages in the outbox).</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);

    byte[] Unprotect(byte[] data);
}
