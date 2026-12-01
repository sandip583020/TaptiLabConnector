using Tapti.LabConnector.Service.Hosting;

namespace Tapti.LabConnector.Tests;

public sealed class MachineRuntimeStateTests
{
    private static readonly DateTime Today = new(2026, 11, 30, 23, 50, 0);

    [Fact]
    public void State_MessagesToday_ResetsAtMidnight()
    {
        var state = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000");
        state.RecordMessage(Today);
        state.RecordMessage(Today.AddMinutes(1));

        state.Snapshot(Today.AddMinutes(5)).MessagesToday.Should().Be(2);
        state.Snapshot(Today.AddMinutes(15)).MessagesToday.Should().Be(0, "a new day started");
        state.Snapshot(Today.AddMinutes(15)).LastMessageAt.Should().Be(Today.AddMinutes(1));

        state.RecordMessage(Today.AddMinutes(20));
        state.Snapshot(Today.AddMinutes(21)).MessagesToday.Should().Be(1);
    }

    [Fact]
    public void State_StaleDisconnect_DoesNotHideNewerConnection()
    {
        var state = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000");
        var first = state.MarkConnected("192.168.1.20");
        var second = state.MarkConnected("192.168.1.21");

        state.MarkDisconnected(first);
        state.Snapshot(Today).IsConnected.Should().BeTrue();
        state.Snapshot(Today).PeerIP.Should().Be("192.168.1.21");

        state.MarkDisconnected(second);
        state.Snapshot(Today).IsConnected.Should().BeFalse();
    }

    [Fact]
    public void State_RefusedPeer_LatestRefusalKept()
    {
        var state = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000 (only 192.168.0.10)");
        state.Snapshot(Today).RefusedPeerIP.Should().BeNull();
        state.Snapshot(Today).RefusedAt.Should().BeNull();

        state.RecordRefusedPeer("192.168.0.127", Today);
        state.RecordRefusedPeer("192.168.0.128", Today.AddMinutes(1));

        var snapshot = state.Snapshot(Today.AddMinutes(2));
        snapshot.RefusedPeerIP.Should().Be("192.168.0.128");
        snapshot.RefusedAt.Should().Be(Today.AddMinutes(1));
    }

    [Fact]
    public void State_Problem_KeptUntilNextStoredMessage()
    {
        var state = new MachineRuntimeState(Guid.NewGuid(), "XN-550", "LAN port 5000");
        state.Snapshot(Today).LastProblem.Should().BeNull();

        state.RecordProblem("XN-550 sent data that is not ASTM");
        state.Snapshot(Today).LastProblem.Should().Be("XN-550 sent data that is not ASTM");

        state.RecordMessage(Today);
        state.Snapshot(Today).LastProblem.Should().BeNull("a stored message proves the format is right");
    }
}
