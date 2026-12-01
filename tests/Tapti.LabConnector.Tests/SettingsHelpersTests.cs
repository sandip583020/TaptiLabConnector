using System.Text;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Settings;

namespace Tapti.LabConnector.Tests;

public sealed class CaptureMachineRowsTests
{
    [Fact]
    public void Rows_RoundTripWithSettings()
    {
        var machines = new List<CaptureMachine>
        {
            new() { Name = "XN-550", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1.20" },
            new() { Name = "Old analyzer", ConnectionType = "Serial", ComPort = "COM3", BaudRate = 9600, DataBits = 8, Parity = "None", StopBits = 1 },
        };

        var rows = CaptureMachineRows.FromSettings(machines);
        CaptureMachineRows.Validate(rows).Should().BeEmpty();
        CaptureMachineRows.ToSettings(rows).Should().BeEquivalentTo(machines);
    }

    [Fact]
    public void Rows_Validate_ActionableErrors()
    {
        var rows = new List<CaptureMachineRow>
        {
            new() { Name = "", ConnectionType = "Lan", ListenPort = "5000" },
            new() { Name = "XN-550", ConnectionType = "Lan", ListenPort = "70000" },
            new() { Name = "XP-100", ConnectionType = "Lan", ListenPort = "5001", AllowedPeerIP = "192.168.1" },
            new() { Name = "Serial one", ConnectionType = "Serial", ComPort = "" },
            new() { Name = "Dup", ConnectionType = "Lan", ListenPort = "5001" },
        };

        var errors = CaptureMachineRows.Validate(rows);

        errors.Should().Contain("Row 1: enter the machine name");
        errors.Should().Contain("XN-550: the LAN port must be a number from 1024 to 65535");
        errors.Should().Contain("XP-100: allowed analyzer IP \"192.168.1\" must be an IPv4 address such as 192.168.1.20");
        errors.Should().Contain("Serial one: enter the COM port, e.g. COM3");
        errors.Should().Contain("Dup: port 5001 is already used by XP-100");
    }

    [Fact]
    public void Rows_EmptyTrailingRowIgnored()
    {
        var rows = new List<CaptureMachineRow> { new() { Name = "XN-550", ConnectionType = "Lan", ListenPort = "5000", AllowedPeerIP = "192.168.1.20" }, new() };

        CaptureMachineRows.Validate(rows).Should().BeEmpty();
        CaptureMachineRows.ToSettings(rows).Should().ContainSingle();
    }
}

public sealed class CaptureMachineRowsAllowedIpTests
{
    [Fact]
    public void Rows_LanWithoutAllowedIp_Error()
    {
        var rows = new List<CaptureMachineRow> { new() { Name = "XN-550", ConnectionType = "Lan", ListenPort = "5000" } };

        CaptureMachineRows.Validate(rows).Should().ContainSingle()
            .Which.Should().Be("XN-550: enter the analyzer PC's IP address — without it any computer on the network could send results");
    }
}

public sealed class TestTargetsTests
{
    [Fact]
    public void Targets_PairedMode_LanMachinesFromSavedConfig()
    {
        var config = new CachedConfig(DateTime.Now, new ConnectorConfig(Guid.NewGuid(), "Lab PC", "Active", "1", null,
        [
            new MachineConfig(Guid.NewGuid(), "XN-550", "SysmexXnL", "Astm1381", "Lan", 5000, "192.168.1.20", null, null, null, null, null),
            new MachineConfig(Guid.NewGuid(), "XP-100", "SysmexXnL", "Astm1381", "Lan", 5001, null, null, null, null, null, null),
            new MachineConfig(Guid.NewGuid(), "Old", "SysmexXnL", "Astm1381", "Serial", null, null, "COM3", 9600, 8, "None", 1),
        ]));

        var targets = TestTargets.From(new ConnectorSettings(), config);

        targets.Select(t => t.Display).Should().Equal("XN-550 (port 5000)", "XP-100 (port 5001)");
        targets[0].Note.Should().Contain("only 192.168.1.20").And.Contain("127.0.0.1");
        targets[1].Note.Should().BeNull();
    }

    [Fact]
    public void Targets_CaptureMode_FromCaptureMachines_LoopbackAllowedHasNoNote()
    {
        var settings = new ConnectorSettings
        {
            CaptureOnly = true,
            CaptureMachines = [new CaptureMachine { Name = "XN-550", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "127.0.0.1" }],
        };

        var targets = TestTargets.From(settings, savedConfig: null);

        targets.Should().ContainSingle().Which.Should().Be(new TestTarget("XN-550", 5000, null));
    }
}

public sealed class LogTailTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TaptiLogTail", Guid.NewGuid().ToString("N"));

    public LogTailTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Tail_ReturnsOnlyNewText_WhileWriterKeepsFileOpen()
    {
        var path = Path.Combine(_dir, "connector-20261130.log");
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var tail = new LogTail();
        writer.Write(Encoding.UTF8.GetBytes("line 1\r\n"));
        writer.Flush();

        tail.ReadNew(path).Should().Be("line 1\r\n");
        tail.ReadNew(path).Should().BeEmpty();

        writer.Write(Encoding.UTF8.GetBytes("line 2\r\n"));
        writer.Flush();
        tail.ReadNew(path).Should().Be("line 2\r\n");
    }

    [Fact]
    public void Tail_NewDayFileOrMissingFile()
    {
        var tail = new LogTail();
        tail.ReadNew(Path.Combine(_dir, "missing.log")).Should().BeEmpty();

        var day1 = Path.Combine(_dir, "trace-20261130.log");
        File.WriteAllText(day1, "a\r\n");
        tail.ReadNew(day1).Should().Be("a\r\n");

        var day2 = Path.Combine(_dir, "trace-20261201.log");
        File.WriteAllText(day2, "b\r\n");
        tail.ReadNew(day2).Should().Be("b\r\n", "a new file is read from its start");
    }

    [Fact]
    public void Tail_FirstReadOfLargeFile_OnlyTheEnd()
    {
        var path = Path.Combine(_dir, "connector-20261130.log");
        File.WriteAllText(path, new string('x', 500_000) + "\r\nlast line\r\n");

        var text = new LogTail(maxInitialChars: 1000).ReadNew(path);

        text.Length.Should().BeLessThanOrEqualTo(1000);
        text.Should().EndWith("last line\r\n");
    }

    [Fact]
    public void LiveLog_CurrentFiles()
    {
        var paths = new ConnectorPaths(_dir);
        var day = new DateTime(2026, 11, 30, 9, 0, 0);

        LiveLogFiles.ConnectorLog(paths, day).Should().Be(Path.Combine(paths.LogsDirectory, "connector-20261130.log"));
        LiveLogFiles.MessageTrace(paths, day).Should().Be(Path.Combine(paths.TraceDirectory, "trace-20261130.log"));
    }
}
