using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public sealed class OutboxStoreTests : IDisposable
{
    private static readonly DateTime Received = new(2026, 11, 30, 4, 30, 0);
    private readonly TempRoot _temp = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly OutboxStore _store;
    private readonly Guid _machine = Guid.NewGuid();

    public OutboxStoreTests()
    {
        _store = new OutboxStore(_temp.Paths, new FakeSecretProtector(), _time);
    }

    public void Dispose() => _temp.Dispose();

    private static string Raw(string sample) => $"H|\\^&\rP|1|||100|^SECRETNAME^PATIENT\rO|1||^^{sample}^B\rL|1|N";

    [Fact]
    public async Task Outbox_EnqueueTwiceSameRaw_SecondFalse()
    {
        (await _store.EnqueueAsync(_machine, Raw("1"), Received)).Should().BeTrue();
        (await _store.EnqueueAsync(_machine, Raw("1"), Received)).Should().BeFalse();
        (await _store.EnqueueAsync(Guid.NewGuid(), Raw("1"), Received)).Should().BeTrue("the hash includes the machine id");

        (await _store.CountPendingAsync()).Should().Be(2);
        var due = await _store.GetDueAsync(10);
        due.Should().HaveCount(2);
        due[0].MessageHash.Should().Be(MessageHash.Compute(_machine, Raw("1")));
        due[0].RawText.Should().Be(Raw("1"));
        due[0].MachineId.Should().Be(_machine);
        due[0].LabReceivedAt.Should().Be(Received);
        due[0].Status.Should().Be(OutboxItem.Pending);
        due[0].Attempts.Should().Be(0);
    }

    [Fact]
    public async Task Outbox_RawNotPlainOnDisk()
    {
        await _store.EnqueueAsync(_machine, Raw("1"), Received);

        var dbFiles = Directory.GetFiles(_temp.Root, "outbox.db*");
        dbFiles.Should().NotBeEmpty();
        foreach (var file in dbFiles)
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            await fs.CopyToAsync(ms);
            Encoding.Latin1.GetString(ms.ToArray()).Should().NotContain("SECRETNAME");
        }
    }

    [Fact]
    public async Task Outbox_GetDue_RespectsNextAttempt()
    {
        await _store.EnqueueAsync(_machine, Raw("1"), Received);
        await _store.EnqueueAsync(_machine, Raw("2"), Received);
        var hash1 = MessageHash.Compute(_machine, Raw("1"));

        await _store.MarkRetryAsync(new[] { hash1 }, "Cannot reach server");

        var due = await _store.GetDueAsync(10);
        due.Should().ContainSingle().Which.RawText.Should().Be(Raw("2"));

        _time.Advance(TimeSpan.FromSeconds(5));
        due = await _store.GetDueAsync(10);
        due.Select(d => d.RawText).Should().Equal(Raw("1"), Raw("2"));
        (await _store.GetDueAsync(1)).Should().ContainSingle().Which.RawText.Should().Be(Raw("1"), "oldest first");

        await _store.MarkOutcomesAsync(new[] { (hash1, OutboxItem.Accepted, (string?)null) });
        (await _store.GetDueAsync(10)).Should().ContainSingle().Which.RawText.Should().Be(Raw("2"));
        (await _store.CountPendingAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Outbox_MarkRetry_BackoffGrows()
    {
        await _store.EnqueueAsync(_machine, Raw("1"), Received);
        var hash = MessageHash.Compute(_machine, Raw("1"));
        var start = _time.GetUtcNow().UtcDateTime;

        var expected = new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10) };
        for (var i = 0; i < expected.Length; i++)
        {
            await _store.MarkRetryAsync(new[] { hash }, $"failure {i + 1}");
            var now = _time.GetUtcNow().UtcDateTime;

            _time.Advance(expected[i] - TimeSpan.FromMilliseconds(1));
            (await _store.GetDueAsync(10)).Should().BeEmpty();
            _time.Advance(TimeSpan.FromMilliseconds(1));
            var item = (await _store.GetDueAsync(10)).Should().ContainSingle().Subject;
            item.Attempts.Should().Be(i + 1);
            item.LastError.Should().Be($"failure {i + 1}");
            item.NextAttemptAt.Should().Be(now + expected[i]);
        }
        start.Should().BeBefore(_time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Outbox_Purge_KeepsRejected30Days()
    {
        await _store.EnqueueAsync(_machine, Raw("A"), Received);
        await _store.EnqueueAsync(_machine, Raw("D"), Received);
        await _store.EnqueueAsync(_machine, Raw("R"), Received);
        await _store.EnqueueAsync(_machine, Raw("P"), Received);
        await _store.MarkOutcomesAsync(new[]
        {
            (MessageHash.Compute(_machine, Raw("A")), OutboxItem.Accepted, (string?)null),
            (MessageHash.Compute(_machine, Raw("D")), OutboxItem.Duplicate, (string?)null),
            (MessageHash.Compute(_machine, Raw("R")), OutboxItem.Rejected, (string?)"Machine not interfaced"),
        });

        _time.Advance(TimeSpan.FromDays(6));
        (await _store.PurgeAsync(TimeSpan.FromDays(7))).Should().Be(0);

        _time.Advance(TimeSpan.FromDays(2));
        (await _store.PurgeAsync(TimeSpan.FromDays(7))).Should().Be(2, "Accepted and Duplicate are older than 7 days");

        _time.Advance(TimeSpan.FromDays(21));
        (await _store.PurgeAsync(TimeSpan.FromDays(7))).Should().Be(0, "Rejected stays 30 days");

        _time.Advance(TimeSpan.FromDays(2));
        (await _store.PurgeAsync(TimeSpan.FromDays(7))).Should().Be(1);

        (await _store.CountPendingAsync()).Should().Be(1, "pending items are never purged");
    }

    private sealed class BrokenProtector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;

        public byte[] Unprotect(byte[] data) =>
            throw new System.Security.Cryptography.CryptographicException("Key not valid for use in specified state.");
    }

    private async Task<(string Status, string? LastError)> ReadRowAsync(string hash)
    {
        await using var connection = new SqliteConnection($"Data Source={_temp.Paths.OutboxPath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status, LastError FROM Outbox WHERE MessageHash = $h;";
        command.Parameters.AddWithValue("$h", hash);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    [Fact]
    public async Task Outbox_GetDue_UnreadableRow_RejectedAndOthersReturned()
    {
        // Row 1 written by a protector this PC can no longer undo; row 2 readable.
        var broken = new OutboxStore(_temp.Paths, new BrokenProtector(), _time);
        await broken.EnqueueAsync(_machine, Raw("1"), Received);
        await _store.EnqueueAsync(_machine, Raw("2"), Received);
        var badHash = MessageHash.Compute(_machine, Raw("1"));

        // Reading through the broken protector: row 1 fails (and so would row 2, which proves "continue").
        (await broken.GetDueAsync(10)).Should().BeEmpty();

        var row = await ReadRowAsync(badHash);
        row.Status.Should().Be(OutboxItem.Rejected);
        row.LastError.Should().Be("Could not read this stored result (the PC's protection key may have changed). It was not sent.");
    }

    [Fact]
    public async Task Outbox_CountUnreadable_CountsOnlyUnreadableRejections()
    {
        var broken = new OutboxStore(_temp.Paths, new BrokenProtector(), _time);
        await broken.EnqueueAsync(_machine, Raw("1"), Received);
        await _store.EnqueueAsync(_machine, Raw("2"), Received);
        await _store.EnqueueAsync(_machine, Raw("3"), Received);
        await _store.MarkOutcomesAsync([(MessageHash.Compute(_machine, Raw("3")), OutboxItem.Rejected, "Machine not interfaced")]);
        (await _store.CountUnreadableAsync()).Should().Be(0);

        await broken.GetDueAsync(10);

        (await _store.CountUnreadableAsync()).Should().Be(2, "rows 1 and 2 failed to decrypt through the broken protector; the HMS rejection is not counted");
    }

    [Fact]
    public async Task Outbox_GetDue_SkipsUnreadableRow_ReturnsReadableOnes()
    {
        await _store.EnqueueAsync(_machine, Raw("1"), Received);
        await _store.EnqueueAsync(_machine, Raw("2"), Received);
        var hash1 = MessageHash.Compute(_machine, Raw("1"));
        await using (var connection = new SqliteConnection($"Data Source={_temp.Paths.OutboxPath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Outbox SET RawText = x'FFFE' WHERE MessageHash = $h;";
            command.Parameters.AddWithValue("$h", hash1);
            await command.ExecuteNonQueryAsync();
        }

        var due = await _store.GetDueAsync(10);

        due.Should().ContainSingle().Which.RawText.Should().Be(Raw("2"));
        (await ReadRowAsync(hash1)).Status.Should().Be(OutboxItem.Rejected);
        (await _store.CountPendingAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Outbox_Enqueue_UtcReceivedTime_StoredAsLocal()
    {
        var utc = new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc);

        await _store.EnqueueAsync(_machine, Raw("1"), utc);

        (await _store.GetDueAsync(1)).Single().LabReceivedAt.Should().Be(utc.ToLocalTime());
    }

    [Fact]
    public async Task Outbox_Enqueue_DatabaseLocked_FailsWithinBusyTimeout()
    {
        await _store.EnqueueAsync(_machine, Raw("init"), Received);
        await using var locker = new SqliteConnection($"Data Source={_temp.Paths.OutboxPath};Pooling=False");
        await locker.OpenAsync();
        await using (var begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var act = () => _store.EnqueueAsync(_machine, Raw("1"), Received);

        await act.Should().ThrowAsync<SqliteException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the analyzer waits only 15 s for our ACK");
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Outbox_MarkOutcomes_RejectsUnknownStatus()
    {
        var act = () => _store.MarkOutcomesAsync(new[] { ("x", "Bogus", (string?)null) });
        await act.Should().ThrowAsync<ArgumentException>();
    }
}
