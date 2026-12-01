using System.Security.AccessControl;
using System.Security.Principal;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public sealed class ConnectorFolderAclTests
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    [Fact]
    public void ServiceSid_MatchesWindowsAlgorithm()
    {
        // Windows' own service SID for TrustedInstaller (documented, stable on every Windows install).
        ConnectorFolderAcl.ServiceSid("TrustedInstaller").Value
            .Should().Be("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        ConnectorFolderAcl.ServiceSid("TaptiLabConnector").Value.Should().StartWith("S-1-5-80-");
    }

    [Fact]
    public void Build_ProtectedSystemAdminsFullServiceModify()
    {
        var security = ConnectorFolderAcl.Build();

        security.AreAccessRulesProtected.Should().BeTrue("nothing is inherited from ProgramData (where Users can read)");
        var rules = Rules(security);
        rules.Should().HaveCount(3);
        rules.Should().ContainSingle(r => r.Sid == System && r.Rights.HasFlag(FileSystemRights.FullControl));
        rules.Should().ContainSingle(r => r.Sid == Administrators && r.Rights.HasFlag(FileSystemRights.FullControl));
        rules.Should().ContainSingle(r => r.Sid == ConnectorFolderAcl.ServiceSid(ConnectorFolderAcl.ServiceName)
            && r.Rights.HasFlag(FileSystemRights.Modify) && !r.Rights.HasFlag(FileSystemRights.ChangePermissions));
        rules.Should().OnlyContain(r => r.Inheritance == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
        ConnectorFolderAcl.FindProblem(security).Should().BeNull();
    }

    [Fact]
    public void FindProblem_InheritedOrExtraAccess_Reported()
    {
        var inherited = ConnectorFolderAcl.Build();
        inherited.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        ConnectorFolderAcl.FindProblem(inherited).Should().Contain("inherits");

        var usersCanRead = ConnectorFolderAcl.Build();
        usersCanRead.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        ConnectorFolderAcl.FindProblem(usersCanRead).Should().Contain(Users.Translate(typeof(NTAccount)).Value);

        var noService = new DirectorySecurity();
        noService.SetAccessRuleProtection(true, false);
        noService.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        ConnectorFolderAcl.FindProblem(noService).Should().Contain("TaptiLabConnector");
    }

    [ElevatedFact]
    public void Apply_Elevated_FolderGetsProtectedAcl()
    {
        var root = Path.Combine(Path.GetTempPath(), "TaptiAclTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ConnectorFolderAcl.Apply(root).Should().BeNull();
            ConnectorFolderAcl.FindProblem(new DirectoryInfo(root).GetAccessControl()).Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static List<(SecurityIdentifier Sid, FileSystemRights Rights, InheritanceFlags Inheritance)> Rules(DirectorySecurity security) =>
        security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => ((SecurityIdentifier)r.IdentityReference, r.FileSystemRights, r.InheritanceFlags))
            .ToList();
}

/// <summary>Runs only in an elevated (administrator) test run; skipped otherwise.</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Skip = "Needs an elevated (administrator) test run to change folder permissions.";
        }
    }
}
