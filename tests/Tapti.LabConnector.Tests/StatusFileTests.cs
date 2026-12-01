using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public sealed class StatusFileTests : IDisposable
{
    private readonly TempRoot _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Status_ReadWhenMissing_Null()
    {
        StatusFile.Read(_temp.Paths).Should().BeNull();
    }

    [Fact]
    public void Status_WriteRead_RoundTrip()
    {
        var status = new ConnectorStatus
        {
            UpdatedAt = new DateTime(2026, 11, 30, 10, 15, 0),
            ServiceVersion = "1.0.0",
            Mode = ConnectorMode.Paired,
            ConnectorStatusFromHms = "Active",
            IsHmsReachable = true,
            LastHmsContactAt = new DateTime(2026, 11, 30, 10, 14, 30),
            QueueLength = 3,
            LastError = null,
            Machines = new List<MachineStatus>
            {
                new()
                {
                    Id = Guid.NewGuid(), Name = "XN-550", ConnectionText = "LAN port 5000 (only 192.168.1.20)",
                    IsConnected = true, PeerIP = "192.168.1.20", LastMessageAt = new DateTime(2026, 11, 30, 10, 0, 0), MessagesToday = 42,
                },
            },
        };

        StatusFile.Write(_temp.Paths, status);
        StatusFile.Write(_temp.Paths, status with { QueueLength = 4 });
        var read = StatusFile.Read(_temp.Paths);

        read.Should().BeEquivalentTo(status with { QueueLength = 4 });
        File.ReadAllText(_temp.Paths.StatusPath).Should().Contain("\"mode\": \"Paired\"");
    }
}
