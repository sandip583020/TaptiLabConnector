using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapti.LabConnector.Core.Cloud;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>
/// Local copy of the HMS orders for host query (<c>orders.db</c>, SQLite WAL): sample number +
/// machine → test codes. No patient identifiers are stored. An entry expires at the order's
/// <c>expiresAt</c> from HMS, or — when HMS sends none — <see cref="Retention"/> after it was first
/// received (later updates never extend it). The incremental sync
/// position (<c>since</c> ticks) is stored with the connector it belongs to, so a re-paired
/// connector starts from an empty cache.
/// </summary>
public sealed class OrderCacheStore
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(48);

    private const string DateFormat = "yyyy-MM-dd HH:mm:ss.fffffff";
    private const string ConnectorKey = "connector";
    private const string SinceKey = "since";

    private readonly TimeProvider _time;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public OrderCacheStore(ConnectorPaths paths, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.OrderCachePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5, // a query lookup must stay within the analyzer's reply window
        }.ToString();
    }

    /// <summary>
    /// The next <c>since</c> for <paramref name="connectorId"/>. When the cache belongs to another
    /// connector (re-paired), it is emptied first and 0 is returned.
    /// </summary>
    public async Task<long> GetSinceAsync(Guid connectorId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var owner = await GetStateAsync(connection, ConnectorKey, ct).ConfigureAwait(false);
        if (!string.Equals(owner, connectorId.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM order_cache;", ct).ConfigureAwait(false);
            await SetStateAsync(connection, transaction, SinceKey, "0", ct).ConfigureAwait(false);
            await SetStateAsync(connection, transaction, ConnectorKey, connectorId.ToString("D"), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return 0;
        }

        var since = await GetStateAsync(connection, SinceKey, ct).ConfigureAwait(false);
        return long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    /// <summary>
    /// Applies one page from HMS in one transaction: cancelled entries are removed, the others
    /// inserted or replaced; then <paramref name="serverTicks"/> becomes the next <c>since</c>.
    /// Entries with no sample number or no codes are removed as well (nothing to order).
    /// </summary>
    public async Task ApplyPageAsync(IReadOnlyList<LabConnectorOrder> orders, long serverTicks, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(orders);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ApplyOrdersAsync(connection, transaction, orders, ct).ConfigureAwait(false);
        await SetStateAsync(connection, transaction, SinceKey, serverTicks.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stores one order found by a live lookup (no change to <c>since</c>); a cancelled one is removed.</summary>
    public async Task PutAsync(LabConnectorOrder order, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ApplyOrdersAsync(connection, transaction, new[] { order }, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The codes for the tube on the machine, or null when not cached (or expired).</summary>
    public async Task<IReadOnlyList<string>?> GetAsync(string sampleNo, Guid machineId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sampleNo);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT codes FROM order_cache WHERE sample_no = $sample AND machine_id = $machine AND expires_at > $now;";
        command.Parameters.AddWithValue("$sample", sampleNo.Trim());
        command.Parameters.AddWithValue("$machine", machineId.ToString("D"));
        command.Parameters.AddWithValue("$now", Format(UtcNow()));
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string json)
        {
            return null;
        }
        var codes = JsonSerializer.Deserialize<List<string>>(json);
        return codes is { Count: > 0 } ? codes : null;
    }

    /// <summary>Removes expired entries.</summary>
    public async Task<int> PurgeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM order_cache WHERE expires_at <= $now;";
        command.Parameters.AddWithValue("$now", Format(UtcNow()));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM order_cache;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task ApplyOrdersAsync(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<LabConnectorOrder> orders, CancellationToken ct)
    {
        await using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO order_cache (sample_no, machine_id, codes, updated_at, expires_at)
            VALUES ($sample, $machine, $codes, $now, $expires)
            ON CONFLICT(sample_no, machine_id) DO UPDATE SET
                codes = excluded.codes,
                updated_at = excluded.updated_at,
                -- HMS's expiry wins; without one the first receipt's 48 hours stand (an update never extends them).
                expires_at = CASE WHEN $explicit = 1 THEN excluded.expires_at ELSE order_cache.expires_at END;
            """;
        var now = UtcNow();
        var upsertSample = upsert.Parameters.Add("$sample", SqliteType.Text);
        var upsertMachine = upsert.Parameters.Add("$machine", SqliteType.Text);
        var upsertCodes = upsert.Parameters.Add("$codes", SqliteType.Text);
        var upsertExpires = upsert.Parameters.Add("$expires", SqliteType.Text);
        var upsertExplicit = upsert.Parameters.Add("$explicit", SqliteType.Integer);
        upsert.Parameters.AddWithValue("$now", Format(now));

        await using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM order_cache WHERE sample_no = $sample AND machine_id = $machine;";
        var deleteSample = delete.Parameters.Add("$sample", SqliteType.Text);
        var deleteMachine = delete.Parameters.Add("$machine", SqliteType.Text);

        foreach (var order in orders)
        {
            var sampleNo = order.SampleNo?.Trim();
            if (string.IsNullOrEmpty(sampleNo))
            {
                continue;
            }
            var codes = (order.Codes ?? new List<string>())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var machine = order.LabReportMachineID.ToString("D");
            if (order.Cancelled || codes.Count == 0)
            {
                deleteSample.Value = sampleNo;
                deleteMachine.Value = machine;
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                continue;
            }
            upsertSample.Value = sampleNo;
            upsertMachine.Value = machine;
            upsertCodes.Value = JsonSerializer.Serialize(codes);
            upsertExpires.Value = Format(order.ExpiresAt is { } expiresAt ? ToUtc(expiresAt) : now + Retention);
            upsertExplicit.Value = order.ExpiresAt.HasValue ? 1 : 0;
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<string?> GetStateAsync(SqliteConnection connection, string key, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sync_state WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task SetStateAsync(SqliteConnection connection, SqliteTransaction transaction, string key, string value, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO sync_state (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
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
                CREATE TABLE IF NOT EXISTS order_cache (
                    sample_no  TEXT NOT NULL,
                    machine_id TEXT NOT NULL,
                    codes      TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    PRIMARY KEY (sample_no, machine_id)
                );
                CREATE TABLE IF NOT EXISTS sync_state (
                    key   TEXT NOT NULL PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await AddExpiryColumnIfMissingAsync(connection, ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// A cache file from before expires_at existed: it is emptied and synced again from the start (it is
    /// only a copy of HMS), then gets the column and its index.
    /// </summary>
    private static async Task AddExpiryColumnIfMissingAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('order_cache') WHERE name = 'expires_at';";
            if (Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0)
            {
                await using var migrate = connection.CreateCommand();
                migrate.CommandText = $"""
                    DELETE FROM order_cache;
                    DELETE FROM sync_state WHERE key = '{SinceKey}';
                    ALTER TABLE order_cache ADD COLUMN expires_at TEXT NOT NULL DEFAULT '';
                    """;
                await migrate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await using var index = connection.CreateCommand();
        index.CommandText = "DROP INDEX IF EXISTS IX_order_cache_updated; CREATE INDEX IF NOT EXISTS IX_order_cache_expires ON order_cache (expires_at);";
        await index.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>HMS sends local wall-clock times; the cache compares in UTC.</summary>
    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime();

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private static string Format(DateTime value) => value.ToString(DateFormat, CultureInfo.InvariantCulture);
}
