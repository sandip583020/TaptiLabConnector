using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Messages;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>
/// Durable local queue (<c>outbox.db</c>, SQLite WAL, synchronous FULL). A message is in here,
/// on disk, before the analyzer gets the ACK of its last frame. Raw text is stored protected.
/// </summary>
public sealed class OutboxStore
{
    private const string DateFormat = "yyyy-MM-dd HH:mm:ss.fffffff";
    /// <summary>LastError of a row that can no longer be decrypted or parsed; it is marked Rejected.</summary>
    public const string UnreadableRowError =
        "Could not read this stored result (the PC's protection key may have changed). It was not sent.";

    /// <summary>
    /// SQLite busy wait for an enqueue. Short on purpose: the analyzer waits 15 s for our ACK, so a
    /// locked database must fail fast and become a NAK (the analyzer resends) rather than a timeout.
    /// </summary>
    private const int EnqueueBusyTimeoutSeconds = 5;

    private static readonly TimeSpan RejectedRetention = TimeSpan.FromDays(30);

    /// <summary>A queued graph whose message is no longer in the queue after this long is given up.</summary>
    public static readonly TimeSpan OrphanImageAge = TimeSpan.FromDays(7);

    /// <summary>LastError of a graph given up because its result was refused or is gone.</summary>
    public const string OrphanImageError = "The result of this graph was refused by HMS or is no longer queued; the graph is not sent.";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ISecretProtector _protector;
    private readonly TimeProvider _time;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public OutboxStore(ConnectorPaths paths, ISecretProtector protector, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.OutboxPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // No pooled handles left open on the file between the few operations per minute.
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString();
    }

    /// <summary>
    /// Queues a message. Returns false when the same message (same hash) is already queued or done.
    /// <paramref name="labReceivedAt"/> is stored as local wall-clock time (a UTC value is converted).
    /// Throws <see cref="SqliteException"/> when the database stays locked for 5 s.
    /// </summary>
    public async Task<bool> EnqueueAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var hash = MessageHash.Compute(machineId, rawText);
        var now = UtcNow();
        var protectedRaw = _protector.Protect(Encoding.UTF8.GetBytes(rawText));
        if (labReceivedAt.Kind == DateTimeKind.Utc)
        {
            labReceivedAt = labReceivedAt.ToLocalTime();
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = EnqueueBusyTimeoutSeconds;
        command.CommandText = """
            INSERT INTO Outbox (MessageHash, MachineId, LabReceivedAt, RawText, Status, Attempts, NextAttemptAt, CreatedAt)
            VALUES ($hash, $machine, $received, $raw, $status, 0, $now, $now)
            ON CONFLICT(MessageHash) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$machine", machineId.ToString("D"));
        command.Parameters.AddWithValue("$received", Format(labReceivedAt));
        command.Parameters.AddWithValue("$raw", protectedRaw);
        command.Parameters.AddWithValue("$status", OutboxItem.Pending);
        command.Parameters.AddWithValue("$now", Format(now));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Pending items whose next attempt is due, oldest first.</summary>
    public async Task<IReadOnlyList<OutboxItem>> GetDueAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, MessageHash, MachineId, LabReceivedAt, RawText, Status, Attempts, NextAttemptAt, LastError, CreatedAt, CompletedAt
            FROM Outbox
            WHERE Status = $status AND NextAttemptAt <= $now
            ORDER BY Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$status", OutboxItem.Pending);
        command.Parameters.AddWithValue("$now", Format(UtcNow()));
        command.Parameters.AddWithValue("$limit", limit);

        var items = new List<OutboxItem>();
        var unreadableIds = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                try
                {
                    items.Add(ReadItem(reader, id));
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or DecoderFallbackException or InvalidCastException)
                {
                    // One damaged row must not block every result queued behind it.
                    unreadableIds.Add(id);
                }
            }
        }

        if (unreadableIds.Count > 0)
        {
            await RejectUnreadableAsync(connection, unreadableIds, ct).ConfigureAwait(false);
        }
        return items;
    }

    private OutboxItem ReadItem(SqliteDataReader reader, long id) => new(
        Id: id,
        MessageHash: reader.GetString(1),
        MachineId: Guid.Parse(reader.GetString(2)),
        LabReceivedAt: Parse(reader.GetString(3)),
        RawText: StrictUtf8.GetString(_protector.Unprotect((byte[])reader[4])),
        Status: reader.GetString(5),
        Attempts: reader.GetInt32(6),
        NextAttemptAt: ParseUtc(reader.GetString(7)),
        LastError: reader.IsDBNull(8) ? null : reader.GetString(8),
        CreatedAt: ParseUtc(reader.GetString(9)),
        CompletedAt: reader.IsDBNull(10) ? null : ParseUtc(reader.GetString(10)));

    private async Task RejectUnreadableAsync(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken ct)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE Outbox SET Status = $rejected, LastError = $error, CompletedAt = $now WHERE Id = $id;";
        update.Parameters.AddWithValue("$rejected", OutboxItem.Rejected);
        update.Parameters.AddWithValue("$error", UnreadableRowError);
        update.Parameters.AddWithValue("$now", Format(UtcNow()));
        var idParam = update.Parameters.Add("$id", SqliteType.Integer);
        foreach (var id in ids)
        {
            idParam.Value = id;
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Records the HMS outcome (Accepted / Duplicate / Rejected) per message.</summary>
    public async Task MarkOutcomesAsync(IReadOnlyList<(string Hash, string Status, string? Message)> outcomes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        foreach (var outcome in outcomes)
        {
            if (outcome.Status is not (OutboxItem.Accepted or OutboxItem.Duplicate or OutboxItem.Rejected))
            {
                throw new ArgumentException($"Unknown outcome \"{outcome.Status}\" for message {outcome.Hash}.", nameof(outcomes));
            }
        }
        if (outcomes.Count == 0)
        {
            return;
        }

        var now = Format(UtcNow());
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Outbox SET Status = $status, LastError = $message, CompletedAt = $now WHERE MessageHash = $hash;";
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var message = command.Parameters.Add("$message", SqliteType.Text);
        var hash = command.Parameters.Add("$hash", SqliteType.Text);
        command.Parameters.AddWithValue("$now", now);

        foreach (var outcome in outcomes)
        {
            status.Value = outcome.Status;
            message.Value = (object?)outcome.Message ?? DBNull.Value;
            hash.Value = outcome.Hash;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Counts a failed attempt and schedules the next one per <see cref="Backoff"/>.</summary>
    public async Task MarkRetryAsync(IReadOnlyList<string> hashes, string error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Count == 0)
        {
            return;
        }

        var now = UtcNow();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT Attempts FROM Outbox WHERE MessageHash = $hash AND Status = $pending;";
        var selectHash = select.Parameters.Add("$hash", SqliteType.Text);
        select.Parameters.AddWithValue("$pending", OutboxItem.Pending);

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE Outbox SET Attempts = $attempts, NextAttemptAt = $next, LastError = $error WHERE MessageHash = $hash;";
        var attemptsParam = update.Parameters.Add("$attempts", SqliteType.Integer);
        var nextParam = update.Parameters.Add("$next", SqliteType.Text);
        var updateHash = update.Parameters.Add("$hash", SqliteType.Text);
        update.Parameters.AddWithValue("$error", error);

        foreach (var hash in hashes)
        {
            selectHash.Value = hash;
            var current = await select.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (current is null)
            {
                continue; // no longer pending
            }

            var attempts = Convert.ToInt32(current, CultureInfo.InvariantCulture) + 1;
            attemptsParam.Value = attempts;
            nextParam.Value = Format(now + Backoff.Delay(attempts));
            updateHash.Value = hash;
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Rows marked Rejected because they could not be read (<see cref="UnreadableRowError"/>).</summary>
    public async Task<int> CountUnreadableAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Outbox WHERE Status = $rejected AND LastError = $error;";
        command.Parameters.AddWithValue("$rejected", OutboxItem.Rejected);
        command.Parameters.AddWithValue("$error", UnreadableRowError);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<int> CountPendingAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Outbox WHERE Status = $pending;";
        command.Parameters.AddWithValue("$pending", OutboxItem.Pending);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Deletes Accepted/Duplicate items completed more than <paramref name="completedOlderThan"/> ago
    /// and Rejected items after 30 days. Pending items are never purged.
    /// </summary>
    public async Task<int> PurgeAsync(TimeSpan completedOlderThan, CancellationToken ct = default)
    {
        var now = UtcNow();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM Outbox
            WHERE (Status IN ($accepted, $duplicate) AND CompletedAt <= $doneCutoff)
               OR (Status = $rejected AND CompletedAt <= $rejectedCutoff);
            """;
        command.Parameters.AddWithValue("$accepted", OutboxItem.Accepted);
        command.Parameters.AddWithValue("$duplicate", OutboxItem.Duplicate);
        command.Parameters.AddWithValue("$rejected", OutboxItem.Rejected);
        command.Parameters.AddWithValue("$doneCutoff", Format(now - completedOlderThan));
        command.Parameters.AddWithValue("$rejectedCutoff", Format(now - RejectedRetention));
        var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return removed + await PurgeImagesAsync(connection, now, completedOlderThan, ct).ConfigureAwait(false);
    }

    // ───────────── Graph images (spec P5): image_outbox, uploaded after their message ─────────────

    /// <summary>
    /// Queues a graph PNG of a stored message. False when the same graph (message, code) is already
    /// queued or done. The bytes are stored protected like the raw text.
    /// </summary>
    public async Task<bool> EnqueueImageAsync(string messageHash, string machineCode, byte[] png, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineCode);
        ArgumentNullException.ThrowIfNull(png);
        var now = Format(UtcNow());
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO image_outbox (MessageHash, MachineCode, Png, Status, Attempts, NextAttemptAt, CreatedAt)
            VALUES ($hash, $code, $png, $status, 0, $now, $now)
            ON CONFLICT(MessageHash, MachineCode) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$hash", messageHash);
        command.Parameters.AddWithValue("$code", machineCode);
        command.Parameters.AddWithValue("$png", _protector.Protect(png));
        command.Parameters.AddWithValue("$status", OutboxItem.Pending);
        command.Parameters.AddWithValue("$now", now);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Pending graphs whose next attempt is due and whose message HMS has already taken (Accepted or
    /// Duplicate), oldest first: a graph never reaches HMS before its result.
    /// </summary>
    public async Task<IReadOnlyList<ImageOutboxItem>> GetDueImagesAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.Id, i.MessageHash, i.MachineCode, i.Png, i.Attempts, i.Refusals
            FROM image_outbox i
            JOIN Outbox o ON o.MessageHash = i.MessageHash
            WHERE i.Status = $pending AND i.NextAttemptAt <= $now AND o.Status IN ($accepted, $duplicate)
            ORDER BY i.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$pending", OutboxItem.Pending);
        command.Parameters.AddWithValue("$accepted", OutboxItem.Accepted);
        command.Parameters.AddWithValue("$duplicate", OutboxItem.Duplicate);
        command.Parameters.AddWithValue("$now", Format(UtcNow()));
        command.Parameters.AddWithValue("$limit", limit);

        var items = new List<ImageOutboxItem>();
        var unreadable = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                try
                {
                    items.Add(new ImageOutboxItem(id, reader.GetString(1), reader.GetString(2), _protector.Unprotect((byte[])reader[3]), reader.GetInt32(4), reader.GetInt32(5)));
                }
                catch (Exception ex) when (ex is CryptographicException or InvalidCastException)
                {
                    unreadable.Add(id);
                }
            }
        }

        foreach (var id in unreadable)
        {
            await MarkImageAsync(connection, id, OutboxItem.Rejected, UnreadableRowError, ct).ConfigureAwait(false);
        }
        return items;
    }

    /// <summary>HMS stored the graph (or already had it).</summary>
    public async Task MarkImageDoneAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await MarkImageAsync(connection, id, OutboxItem.Accepted, null, ct).ConfigureAwait(false);
    }

    /// <summary>HMS refused the graph itself; it is not sent again.</summary>
    public async Task MarkImageRejectedAsync(long id, string message, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await MarkImageAsync(connection, id, OutboxItem.Rejected, message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts a failed attempt and schedules the next one per <see cref="Backoff"/>. <paramref name="refused"/>:
    /// HMS answered about the graph itself (counts toward giving up); false for outages and limits.
    /// </summary>
    public async Task MarkImageRetryAsync(long id, string error, bool refused, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Attempts FROM image_outbox WHERE Id = $id AND Status = $pending;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$pending", OutboxItem.Pending);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not { } current)
        {
            return;
        }
        var attempts = Convert.ToInt32(current, CultureInfo.InvariantCulture) + 1;

        await using var update = connection.CreateCommand();
        update.CommandText = "UPDATE image_outbox SET Attempts = $attempts, Refusals = Refusals + $refused, NextAttemptAt = $next, LastError = $error WHERE Id = $id;";
        update.Parameters.AddWithValue("$refused", refused ? 1 : 0);
        update.Parameters.AddWithValue("$attempts", attempts);
        update.Parameters.AddWithValue("$next", Format(UtcNow() + Backoff.Delay(attempts)));
        update.Parameters.AddWithValue("$error", error);
        update.Parameters.AddWithValue("$id", id);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> CountPendingImagesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM image_outbox WHERE Status = $pending;";
        command.Parameters.AddWithValue("$pending", OutboxItem.Pending);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task MarkImageAsync(SqliteConnection connection, long id, string status, string? message, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE image_outbox SET Status = $status, LastError = $message, CompletedAt = $now WHERE Id = $id;";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Format(UtcNow()));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Graphs follow their message: a graph whose message HMS rejected (or that is no longer in the
    /// queue after <see cref="OrphanImageAge"/>) is given up; done graphs go like done results.
    /// </summary>
    private async Task<int> PurgeImagesAsync(SqliteConnection connection, DateTime now, TimeSpan completedOlderThan, CancellationToken ct)
    {
        await using var giveUp = connection.CreateCommand();
        giveUp.CommandText = """
            UPDATE image_outbox SET Status = $rejected, LastError = $reason, CompletedAt = $now
            WHERE Status = $pending
              AND (MessageHash IN (SELECT MessageHash FROM Outbox WHERE Status = $rejected)
                   OR (CreatedAt <= $orphanCutoff AND MessageHash NOT IN (SELECT MessageHash FROM Outbox)));
            """;
        giveUp.Parameters.AddWithValue("$rejected", OutboxItem.Rejected);
        giveUp.Parameters.AddWithValue("$pending", OutboxItem.Pending);
        giveUp.Parameters.AddWithValue("$reason", OrphanImageError);
        giveUp.Parameters.AddWithValue("$now", Format(now));
        giveUp.Parameters.AddWithValue("$orphanCutoff", Format(now - OrphanImageAge));
        await giveUp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var delete = connection.CreateCommand();
        delete.CommandText = """
            DELETE FROM image_outbox
            WHERE (Status = $accepted AND CompletedAt <= $doneCutoff)
               OR (Status = $rejected AND CompletedAt <= $rejectedCutoff);
            """;
        delete.Parameters.AddWithValue("$accepted", OutboxItem.Accepted);
        delete.Parameters.AddWithValue("$rejected", OutboxItem.Rejected);
        delete.Parameters.AddWithValue("$doneCutoff", Format(now - completedOlderThan));
        delete.Parameters.AddWithValue("$rejectedCutoff", Format(now - RejectedRetention));
        return await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                // FULL: a committed enqueue survives a power cut (we ACK the analyzer right after).
                pragma.CommandText = "PRAGMA synchronous = FULL;";
                await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (!_initialized)
            {
                await InitializeAsync(connection, ct).ConfigureAwait(false);
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(SqliteConnection connection, CancellationToken ct)
    {
        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS Outbox (
                    Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    MessageHash   TEXT    NOT NULL UNIQUE,
                    MachineId     TEXT    NOT NULL,
                    LabReceivedAt TEXT    NOT NULL,
                    RawText       BLOB    NOT NULL,
                    Status        TEXT    NOT NULL,
                    Attempts      INTEGER NOT NULL DEFAULT 0,
                    NextAttemptAt TEXT    NOT NULL,
                    LastError     TEXT    NULL,
                    CreatedAt     TEXT    NOT NULL,
                    CompletedAt   TEXT    NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Outbox_Due ON Outbox (Status, NextAttemptAt, Id);
                CREATE INDEX IF NOT EXISTS IX_Outbox_Completed ON Outbox (Status, CompletedAt);
                CREATE TABLE IF NOT EXISTS image_outbox (
                    Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    MessageHash   TEXT    NOT NULL,
                    MachineCode   TEXT    NOT NULL,
                    Png           BLOB    NOT NULL,
                    Status        TEXT    NOT NULL,
                    Attempts      INTEGER NOT NULL DEFAULT 0,
                    Refusals      INTEGER NOT NULL DEFAULT 0,
                    NextAttemptAt TEXT    NOT NULL,
                    LastError     TEXT    NULL,
                    CreatedAt     TEXT    NOT NULL,
                    CompletedAt   TEXT    NULL,
                    UNIQUE (MessageHash, MachineCode)
                );
                CREATE INDEX IF NOT EXISTS IX_image_outbox_Due ON image_outbox (Status, NextAttemptAt, Id);
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // image_outbox created by an earlier build of this version had no Refusals column.
            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('image_outbox') WHERE name = 'Refusals';";
                if (Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0)
                {
                    await using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE image_outbox ADD COLUMN Refusals INTEGER NOT NULL DEFAULT 0;";
                    await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private static string Format(DateTime value) => value.ToString(DateFormat, CultureInfo.InvariantCulture);

    private static DateTime Parse(string value) =>
        DateTime.ParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);

    private static DateTime ParseUtc(string value) =>
        DateTime.SpecifyKind(Parse(value), DateTimeKind.Utc);
}
