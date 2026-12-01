using Microsoft.Data.Sqlite;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

/// <summary>Reverses bytes: reversible, deterministic and visibly not plain text on disk.</summary>
internal sealed class FakeSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => data.Reverse().ToArray();

    public byte[] Unprotect(byte[] data) => data.Reverse().ToArray();
}

/// <summary>A fresh ProgramData-like root under %TEMP%, deleted on dispose.</summary>
internal sealed class TempRoot : IDisposable
{
    public TempRoot()
    {
        Root = Path.Combine(Path.GetTempPath(), "TaptiLabConnectorTests", Guid.NewGuid().ToString("N"));
        Paths = new ConnectorPaths(Root);
        Paths.EnsureCreated();
    }

    public string Root { get; }

    public ConnectorPaths Paths { get; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
