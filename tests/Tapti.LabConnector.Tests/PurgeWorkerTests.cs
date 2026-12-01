using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Service.Workers;

namespace Tapti.LabConnector.Tests;

public sealed class PurgeWorkerTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Purge_OldOutboxRowsAndOldTraceAndLogFiles()
    {
        var outbox = new OutboxStore(_temp.Paths, new FakeSecretProtector(), _time);
        var machine = Guid.NewGuid();
        await outbox.EnqueueAsync(machine, WorkerTestData.Raw("1"), new DateTime(2026, 11, 30, 5, 0, 0));
        await outbox.MarkOutcomesAsync([(MessageHash.Compute(machine, WorkerTestData.Raw("1")), OutboxItem.Accepted, null)]);

        var oldTrace = Path.Combine(_temp.Paths.TraceDirectory, "trace-20261101.log");
        var newTrace = Path.Combine(_temp.Paths.TraceDirectory, "trace-20261129.log");
        var oldLog = Path.Combine(_temp.Paths.LogsDirectory, "connector-20261101.log");
        foreach (var file in new[] { oldTrace, newTrace, oldLog })
        {
            File.WriteAllText(file, "x");
        }
        var now = _time.GetUtcNow().UtcDateTime;
        File.SetLastWriteTimeUtc(oldTrace, now.AddDays(-15));
        File.SetLastWriteTimeUtc(oldLog, now.AddDays(-15));
        File.SetLastWriteTimeUtc(newTrace, now.AddDays(-1));

        _time.Advance(TimeSpan.FromDays(8));
        var worker = new PurgeWorker(outbox, _temp.Paths, new ListLogger(), _time);
        var delay = await worker.RunOnceAsync(CancellationToken.None);

        delay.Should().Be(TimeSpan.FromHours(1));
        await using (var connection = new SqliteConnection($"Data Source={_temp.Paths.OutboxPath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Outbox;";
            Convert.ToInt32(await command.ExecuteScalarAsync()).Should().Be(0, "accepted rows go after 7 days");
        }
        File.Exists(oldTrace).Should().BeFalse();
        File.Exists(oldLog).Should().BeFalse();
        File.Exists(newTrace).Should().BeTrue();
    }
}
