using System.Security.Cryptography;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Updater;

namespace Tapti.LabConnector.Tests;

public sealed class UpdaterSupportTests
{
    [Theory]
    [InlineData("1.1.0", "1.0.0", true)]
    [InlineData("1.10.0", "1.9.0", true)]
    [InlineData("2.0", "1.9.9", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0", "1.0.0", false)]
    [InlineData("0.9.0", "1.0.0", false)]
    [InlineData("abc", "1.0.0", false)]
    [InlineData(null, "1.0.0", false)]
    [InlineData("1.0.1", "garbage", false)]
    public void UpdateVersion_IsNewer(string? offered, string installed, bool expected) =>
        UpdateVersion.IsNewer(offered, installed).Should().Be(expected);

    [Fact]
    public void PackageHash_MatchesCaseInsensitive_RejectsOther()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pkg-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            var hex = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3, 4 }));

            PackageHash.Matches(path, hex).Should().BeTrue();
            PackageHash.Matches(path, hex.ToLowerInvariant()).Should().BeTrue();
            PackageHash.Matches(path, new string('0', 64)).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UpdateStatusFile_RoundTrip_AndMissingIsNull()
    {
        using var root = new TempRoot();
        UpdateStatusFile.Read(root.Paths).Should().BeNull();

        var written = new UpdateResult
        {
            CheckedAt = new DateTime(2026, 12, 1, 3, 0, 5),
            Outcome = UpdateOutcome.Refused,
            InstalledVersion = "1.0.0",
            OfferedVersion = "1.1.0",
            Message = "The update package is not signed by Tapti Technology.",
        };
        UpdateStatusFile.Write(root.Paths, written);

        UpdateStatusFile.Read(root.Paths).Should().BeEquivalentTo(written);
    }

    [Fact]
    public void StatusTabUpdateLine_NeverChecked_InstalledAndRefused()
    {
        Tapti.LabConnector.Settings.UpdateStatusView.Describe(null).Should().Be((Tapti.LabConnector.Settings.UpdateStatusView.NeverCheckedText, false));

        var installed = Tapti.LabConnector.Settings.UpdateStatusView.Describe(new UpdateResult
        {
            CheckedAt = new DateTime(2026, 12, 1, 3, 0, 0), Outcome = UpdateOutcome.Installed, InstalledVersion = "1.0.0",
            OfferedVersion = "1.1.0", Message = "Version 1.1.0 installed.",
        });
        installed.Text.Should().Be("Updated — 01-12-2026 03:00 AM: Version 1.1.0 installed.");
        installed.IsProblem.Should().BeFalse();

        var refused = Tapti.LabConnector.Settings.UpdateStatusView.Describe(new UpdateResult
        {
            CheckedAt = new DateTime(2026, 12, 1, 15, 30, 0), Outcome = UpdateOutcome.Refused, InstalledVersion = "1.0.0",
            OfferedVersion = "1.1.0", Message = "Version 1.1.0 was not installed: The package is not signed.",
        });
        refused.Text.Should().StartWith("Update refused — 01-12-2026 03:30 PM");
        refused.IsProblem.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("  ", 0)]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", 1)]
    [InlineData("A1B2C3D4E5F60718293A4B5C6D7E8F9012345678; FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", 2)]
    [InlineData("a1 b2 c3 d4 e5 f6 07 18 29 3a 4b 5c 6d 7e 8f 90 12 34 56 78", 1)]
    public void PinnedPublishers_Parse(string? value, int count)
    {
        var pinned = PinnedPublishers.Parse(value);

        pinned.Should().HaveCount(count);
        pinned.All(t => t.Length == 40 && t == t.ToUpperInvariant()).Should().BeTrue();
    }

    [Fact]
    public void PinnedPublishers_MalformedEntry_Throws()
    {
        // A build with a typo in the pinned thumbprint must fail loudly, not silently disable updates.
        var act = () => PinnedPublishers.Parse("A1B2C3;FFFF");
        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void UpdatesFolderAcl_Build_ProtectedSystemAndAdministratorsOnly()
    {
        var security = UpdatesFolderAcl.Build();

        security.AreAccessRulesProtected.Should().BeTrue("nothing inherited from the data folder (where the service account may write)");
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        rules.Should().HaveCount(2);
        rules.Select(r => r.IdentityReference.Value).Should().BeEquivalentTo(new[] { "S-1-5-18", "S-1-5-32-544" });
        rules.Should().OnlyContain(r => r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow
            && r.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.FullControl));
        UpdatesFolderAcl.IsSecured(security).Should().BeTrue();
    }

    [Fact]
    public void UpdatesFolderAcl_IsSecured_RejectsInheritedOrExtraAccess()
    {
        var inherited = UpdatesFolderAcl.Build();
        inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        UpdatesFolderAcl.IsSecured(inherited).Should().BeFalse();

        var extra = UpdatesFolderAcl.Build();
        extra.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        UpdatesFolderAcl.IsSecured(extra).Should().BeFalse();
    }

    [Fact]
    public void AuthenticodeVerifier_UnsignedFile_NotTrusted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"unsigned-{Guid.NewGuid():N}.msi");
        try
        {
            File.WriteAllBytes(path, [0xD0, 0xCF, 0x11, 0xE0, 1, 2, 3]);

            PackageSignature result;
            using (var package = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = new AuthenticodeSignatureVerifier().Verify(package);
            }

            result.IsTrusted.Should().BeFalse();
            result.SignerThumbprint.Should().BeNull();
            result.Problem.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// The real WinVerifyTrust path on a file with an embedded Microsoft signature (the dotnet host). Runs only
    /// where that file exists; on a machine without it the test passes without checking (no signed fixture of
    /// our own exists until the code-signing certificate is bought).
    /// </summary>
    [Fact]
    public void AuthenticodeVerifier_SignedFile_TrustedWithThumbprint()
    {
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (!File.Exists(dotnet))
        {
            return;
        }

        using var package = new FileStream(dotnet, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = new AuthenticodeSignatureVerifier().Verify(package);

        result.IsTrusted.Should().BeTrue(result.Problem);
        result.SignerThumbprint.Should().MatchRegex("^[0-9A-F]{40}$");
    }
}
