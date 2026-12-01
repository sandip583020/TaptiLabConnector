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
}
