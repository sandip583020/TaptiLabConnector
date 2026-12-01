using System.Security.Cryptography;

namespace Tapti.LabConnector.Updater;

/// <summary>SHA-256 of a downloaded package against the hex value HMS offered.</summary>
public static class PackageHash
{
    public static string ComputeHex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Constant-time compare of the file's SHA-256 with <paramref name="expectedHex"/> (any case).</summary>
    public static bool Matches(string path, string expectedHex)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Matches(stream, expectedHex);
    }

    /// <summary>Same, over an already open stream (read from the start).</summary>
    public static bool Matches(Stream package, string expectedHex)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (string.IsNullOrWhiteSpace(expectedHex) || expectedHex.Trim().Length != 64)
        {
            return false;
        }

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedHex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        package.Position = 0;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(package), expected);
    }
}
