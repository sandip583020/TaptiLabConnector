using System.Xml.Linq;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

/// <summary>
/// Keeps the MSI definition in step with the code: the data-folder permissions must be exactly
/// what <see cref="ConnectorFolderAcl"/> verifies at service start, and the service settings must
/// match what the Settings app and the folder ACL expect.
/// </summary>
public sealed class InstallerDefinitionTests
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";
    private static readonly XNamespace Firewall = "http://wixtoolset.org/schemas/v4/wxs/firewall";

    private static XNamespace Task => "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static string InstallerDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TaptiLabConnector.sln")))
        {
            dir = dir.Parent;
        }
        dir.Should().NotBeNull("the tests run inside the repository");
        return Path.Combine(dir!.FullName, "installer", "Tapti.LabConnector.Installer");
    }

    private static XDocument Package() => XDocument.Load(Path.Combine(InstallerDirectory(), "Package.wxs"));

    [Fact]
    public void DataFolder_ProtectedAcl_MatchesConnectorFolderAcl()
    {
        var permission = Package().Descendants(Wix + "PermissionEx").Should().ContainSingle().Subject;
        var sddl = (string)permission.Attribute("Sddl")!;

        sddl.Should().StartWith("D:P", "inheritance from ProgramData (where Users can read) is cut");
        sddl.Should().Contain("(A;OICI;FA;;;SY)").And.Contain("(A;OICI;FA;;;BA)");
        sddl.Should().Contain($"(A;OICI;0x1301bf;;;{ConnectorFolderAcl.ServiceSid(ConnectorFolderAcl.ServiceName).Value})",
            "the service account gets Modify, nothing more");
        sddl.Split('(').Length.Should().Be(4, "exactly three entries: SYSTEM, Administrators, the service");
    }

    [Fact]
    public void Service_VirtualAccountRestartOnFailureAndLocalSubnetFirewall()
    {
        var doc = Package();
        var service = doc.Descendants(Wix + "ServiceInstall").Should().ContainSingle().Subject;
        ((string)service.Attribute("Name")!).Should().Be(ConnectorFolderAcl.ServiceName);
        ((string)service.Attribute("Account")!).Should().Be($@"NT SERVICE\{ConnectorFolderAcl.ServiceName}");
        ((string)service.Attribute("Start")!).Should().Be("auto");

        // Recovery is set with sc.exe (deferred, as SYSTEM, after InstallServices): WiX's ServiceConfig
        // elements cannot give different delays or recover from an error exit code.
        var commands = doc.Descendants(Wix + "SetProperty").Select(p => (string)p.Attribute("Value")!).ToList();
        commands.Should().Contain(c => c.Contains("failure TaptiLabConnector reset= 86400 actions= restart/60000/restart/60000/restart/300000"),
            "restart after 1 min, 1 min, then 5 min");
        commands.Should().Contain(c => c.Contains("failureflag TaptiLabConnector 1"),
            "the service exits with code 1 when a worker fails; that must trigger recovery too");
        doc.Descendants(Wix + "Custom")
            .Where(c => ((string)c.Attribute("Action")!).StartsWith("SetServiceFailure", StringComparison.Ordinal))
            .Select(c => (string)c.Attribute("After")!)
            .Should().HaveCount(2).And.OnlyContain(a => a == "InstallServices");

        var firewall = doc.Descendants(Firewall + "FirewallException").Should().ContainSingle().Subject;
        ((string)firewall.Attribute("Scope")!).Should().Be("localSubnet");
        ((string)firewall.Attribute("Program")!).Should().Be("[#ServiceExe]");
    }

    [Fact]
    public void Package_PerMachineFixedUpgradeCodeAndMajorUpgrade()
    {
        var doc = Package();
        var package = doc.Root!.Element(Wix + "Package")!;
        ((string)package.Attribute("Scope")!).Should().Be("perMachine");
        ((string)package.Attribute("UpgradeCode")!).Should().Be("7DD673F9-A95F-4D66-BED2-43B7EA811D1E", "never change it: upgrades find the old version by it");
        package.Elements(Wix + "MajorUpgrade").Should().ContainSingle();
    }

    [Fact]
    public void Updater_ShippedAndScheduledTaskCreatedOnInstall_DeletedOnUninstallOnly()
    {
        var doc = Package();
        var updater = doc.Descendants(Wix + "File").Should().ContainSingle(f => (string)f.Attribute("Id")! == "UpdaterExe").Subject;
        ((string)updater.Attribute("Source")!).Should().EndWith(@"Updater\Tapti.LabConnector.Updater.exe");
        doc.Descendants(Wix + "File").Should().ContainSingle(f => (string)f.Attribute("Id")! == "UpdaterTaskXml");

        var commands = doc.Descendants(Wix + "SetProperty").ToDictionary(p => (string)p.Attribute("Id")!, p => (string)p.Attribute("Value")!);
        commands["CreateUpdaterTask"].Should().Contain("schtasks.exe").And.Contain("/Create")
            .And.Contain($"/TN \"{UpdaterTaskName}\"").And.Contain("/XML \"[#UpdaterTaskXml]\"").And.Contain("/F");
        commands["DeleteUpdaterTask"].Should().Contain("schtasks.exe").And.Contain("/Delete")
            .And.Contain($"/TN \"{UpdaterTaskName}\"").And.Contain("/F");

        var actions = doc.Descendants(Wix + "CustomAction").ToDictionary(a => (string)a.Attribute("Id")!);
        foreach (var id in new[] { "CreateUpdaterTask", "DeleteUpdaterTask" })
        {
            ((string)actions[id].Attribute("Execute")!).Should().Be("deferred");
            ((string)actions[id].Attribute("Impersonate")!).Should().Be("no", "schtasks runs as SYSTEM");
        }
        ((string)actions["CreateUpdaterTask"].Attribute("Return")!).Should().Be("check");
        ((string)actions["DeleteUpdaterTask"].Attribute("Return")!).Should().Be("ignore", "a missing task must not block uninstall");

        var custom = doc.Descendants(Wix + "Custom").ToDictionary(c => (string)c.Attribute("Action")!);
        ((string)custom["CreateUpdaterTask"].Attribute("After")!).Should().Be("InstallFiles");
        ((string)custom["CreateUpdaterTask"].Attribute("Condition")!).Should().Be("NOT (REMOVE~=\"ALL\")");
        ((string)custom["DeleteUpdaterTask"].Attribute("Before")!).Should().Be("RemoveFiles");
        ((string)custom["DeleteUpdaterTask"].Attribute("Condition")!).Should().Be("REMOVE~=\"ALL\" AND NOT UPGRADINGPRODUCTCODE",
            "an upgrade keeps the task (the new package re-creates it with /F)");
    }

    [Fact]
    public void UpdaterTask_SystemDailyAt3AndAtBootAfter10Minutes_RunsShippedUpdater()
    {
        var task = XDocument.Load(Path.Combine(InstallerDirectory(), "UpdaterTask.xml"));

        task.Descendants(Task + "UserId").Should().ContainSingle().Which.Value.Should().Be("S-1-5-18", "runs as SYSTEM");
        var daily = task.Descendants(Task + "CalendarTrigger").Should().ContainSingle().Subject;
        daily.Element(Task + "StartBoundary")!.Value.Should().EndWith("T03:00:00");
        daily.Element(Task + "ScheduleByDay")!.Element(Task + "DaysInterval")!.Value.Should().Be("1");
        task.Descendants(Task + "BootTrigger").Should().ContainSingle().Which.Element(Task + "Delay")!.Value.Should().Be("PT10M");
        task.Descendants(Task + "MultipleInstancesPolicy").Single().Value.Should().Be("IgnoreNew");
        task.Descendants(Task + "StartWhenAvailable").Single().Value.Should().Be("true", "a PC that was off at 03:00 still checks");
        task.Descendants(Task + "Command").Single().Value.Should().Be(@"%ProgramFiles%\Tapti\LabConnector\Tapti.LabConnector.Updater.exe");

        // The task's path is fixed, so the install folder must be too (INSTALLFOLDER=... is overridden).
        var setDirectory = Package().Descendants(Wix + "SetDirectory").Should().ContainSingle(d => (string)d.Attribute("Id")! == "INSTALLFOLDER").Subject;
        ((string)setDirectory.Attribute("Value")!).Should().Be(@"[ProgramFiles64Folder]Tapti\LabConnector\");
    }

    private const string UpdaterTaskName = "Tapti Lab Connector Updater";
}
