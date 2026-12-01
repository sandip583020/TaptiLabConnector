using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Settings;

namespace Tapti.LabConnector.Tests;

public sealed class StatusViewTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 10, 15, 30);

    private static ConnectorStatus Status(ConnectorMode mode = ConnectorMode.Paired, string? hms = "Active") => new()
    {
        UpdatedAt = Now.AddSeconds(-5),
        ServiceVersion = "1.0.0",
        Mode = mode,
        ConnectorStatusFromHms = hms,
        IsHmsReachable = true,
        LastHmsContactAt = Now.AddSeconds(-40),
        QueueLength = 3,
        Machines =
        [
            new MachineStatus
            {
                Id = Guid.NewGuid(), Name = "XN-550", ConnectionText = "LAN port 5000 (only 192.168.1.20)",
                IsConnected = true, PeerIP = "192.168.1.20", LastMessageAt = Now.AddMinutes(-2), MessagesToday = 14,
            },
        ],
    };

    [Fact]
    public void View_NoStatusOrStale_ServiceNotRunning()
    {
        StatusView.From(null, Now).IsServiceRunning.Should().BeFalse();
        StatusView.From(null, Now).ServiceText.Should().Be("Service is not running");

        var stale = StatusView.From(Status() with { UpdatedAt = Now.AddSeconds(-31) }, Now);
        stale.IsServiceRunning.Should().BeFalse();
        stale.ServiceText.Should().Be("Service is not running");
    }

    [Fact]
    public void View_Running_MapsEveryField()
    {
        var view = StatusView.From(Status(), Now);

        view.IsServiceRunning.Should().BeTrue();
        view.ServiceText.Should().Be("Service running (version 1.0.0)");
        view.ModeText.Should().Be("Connected to HMS");
        view.HmsText.Should().Be("Reachable — last contact 10:14:50");
        view.QueueText.Should().Be("3 results waiting to be sent");
        view.ErrorText.Should().BeNull();
        view.UnreadableText.Should().BeNull();
        var machine = view.Machines.Single();
        machine.ConnectedText.Should().Be("Connected");
        machine.PeerIP.Should().Be("192.168.1.20");
        machine.LastMessageText.Should().Be("10:13:30");
        machine.TodayText.Should().Be("14");
    }

    [Theory]
    [InlineData(ConnectorMode.Paired, "WaitingForApproval", "Waiting for approval in HMS")]
    [InlineData(ConnectorMode.Paired, null, "Paired — waiting for HMS")]
    [InlineData(ConnectorMode.NotPaired, null, "Not paired — pair this connector on the Connection tab")]
    [InlineData(ConnectorMode.CaptureOnly, null, "Capture-only mode: messages are saved to files and not sent to HMS")]
    [InlineData(ConnectorMode.Revoked, "Revoked", "Revoked in HMS — pair again")]
    public void View_ModeTexts(ConnectorMode mode, string? hms, string expected)
    {
        StatusView.From(Status(mode, hms), Now).ModeText.Should().Be(expected);
    }

    [Fact]
    public void View_UnreachableNeverContacted_QueueOfOne()
    {
        var view = StatusView.From(Status() with { IsHmsReachable = false, LastHmsContactAt = null, QueueLength = 1, LastError = "Cannot reach api.example.com" }, Now);

        view.HmsText.Should().Be("Not reachable — never contacted");
        view.QueueText.Should().Be("1 result waiting to be sent");
        view.ErrorText.Should().Be("Cannot reach api.example.com");
    }

    [Fact]
    public void View_UnreadableResults_SupportMessage()
    {
        StatusView.From(Status() with { UnreadableResultCount = 2 }, Now).UnreadableText
            .Should().Be("2 stored results: Some stored results could not be read and were not sent — contact Tapti support");
        StatusView.From(Status() with { UnreadableResultCount = 0 }, Now).UnreadableText.Should().BeNull();
    }

    [Fact]
    public void View_DisconnectedMachineNoMessages()
    {
        var status = Status() with
        {
            Machines = [new MachineStatus { Id = Guid.NewGuid(), Name = "XN-550", ConnectionText = "COM3 9600 8N1", IsConnected = false }],
        };

        var machine = StatusView.From(status, Now).Machines.Single();

        machine.ConnectedText.Should().Be("Not connected");
        machine.PeerIP.Should().Be("—");
        machine.LastMessageText.Should().Be("—");
        machine.TodayText.Should().Be("0");
    }

    [Fact]
    public void View_MachineProblemShown()
    {
        var status = Status() with
        {
            Machines = [new MachineStatus { Id = Guid.NewGuid(), Name = "XN-550", ConnectionText = "LAN port 5000", IsConnected = true, LastProblem = "XN-550 sent data that is not ASTM" }],
        };

        StatusView.From(status, Now).Machines.Single().ProblemText.Should().Be("XN-550 sent data that is not ASTM");
        StatusView.From(Status() with { Machines = [new MachineStatus { Name = "XN-550" }] }, Now).Machines.Single().ProblemText.Should().BeNull();
    }

    [Fact]
    public void View_SerialPortOpenNoAnalyzerYet()
    {
        var status = Status() with
        {
            Machines = [new MachineStatus { Id = Guid.NewGuid(), Name = "Old analyzer", ConnectionText = "COM3 9600 8N1", IsConnected = false, IsLinkOpen = true }],
        };

        StatusView.From(status, Now).Machines.Single().ConnectedText.Should().Be("Port open, waiting for analyzer");
    }
}
