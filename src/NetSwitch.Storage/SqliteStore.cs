using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetSwitch.Core;

namespace NetSwitch.Storage;

/// <summary>Service-owned state. Never open this database from an unprivileged client.</summary>
public sealed class SqliteStore(string databasePath) : ITransactionJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.GetFullPath(databasePath);

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 10
        }.ToString());
        try { await connection.OpenAsync(ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS profiles(id TEXT PRIMARY KEY, name TEXT NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS enrolled(id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS controllers(sid TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pending(singleton INTEGER PRIMARY KEY CHECK(singleton=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS history(
              sequence INTEGER PRIMARY KEY AUTOINCREMENT, timestamp INTEGER NOT NULL, adapter TEXT NOT NULL,
              received INTEGER NOT NULL, sent INTEGER NOT NULL, latency REAL, ipv4 INTEGER NOT NULL, ipv6 INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS history_timestamp ON history(timestamp);
            PRAGMA user_version=1;
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> map,
        CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    public async Task SaveProfileAsync(NetworkProfile profile, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        int size = System.Text.Encoding.UTF8.GetByteCount(json);
        if (size > 32768) throw new InvalidOperationException("A profile may contain at most 32 KiB of configuration.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var budget = connection.CreateCommand();
        budget.Transaction = (SqliteTransaction)transaction;
        budget.CommandText = "SELECT COUNT(*),COALESCE(SUM(length(CAST(json AS BLOB))),0) FROM profiles WHERE id<>$id;";
        budget.Parameters.AddWithValue("$id", profile.Id.ToString());
        await using (var reader = await budget.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            if (reader.GetInt32(0) >= 32 || reader.GetInt64(1) + size > 131072)
                throw new InvalidOperationException("Profile storage is limited to 32 profiles and 128 KiB total configuration.");
        }
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "INSERT INTO profiles(id,name,json) VALUES($id,$name,$json) ON CONFLICT(id) DO UPDATE SET name=$name,json=$json;";
        command.Parameters.AddWithValue("$id", profile.Id.ToString());
        command.Parameters.AddWithValue("$name", profile.Name);
        command.Parameters.AddWithValue("$json", json);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<NetworkProfile>> GetProfilesAsync(CancellationToken ct) => await QueryAsync(
        "SELECT json FROM profiles ORDER BY name COLLATE NOCASE,id;",
        row => JsonSerializer.Deserialize<NetworkProfile>(row.GetString(0), JsonOptions)
            ?? throw new InvalidDataException("Corrupt profile record."), ct);

    public async Task DeleteProfileAsync(Guid id, CancellationToken ct)
    {
        if (await GetSelectedProfileAsync(ct) == id) throw new InvalidOperationException("The active profile cannot be deleted.");
        await ExecuteAsync("DELETE FROM profiles WHERE id=$id;", ct, ("$id", id.ToString()));
    }

    public async Task<IReadOnlyList<Guid>> GetEnrolledAsync(CancellationToken ct) => await QueryAsync(
        "SELECT id FROM enrolled ORDER BY id;", row => Guid.Parse(row.GetString(0)), ct);

    public async Task SetEnrollmentAsync(Guid id, bool enabled, CancellationToken ct)
    {
        if (id == Guid.Empty) throw new ArgumentException("Adapter ID is required.", nameof(id));
        if (!enabled && (await GetProfilesAsync(ct)).Any(p => p.Adapters.Any(a => a.AdapterId == id)))
            throw new InvalidOperationException("Remove this adapter from saved profiles before unenrolling it.");
        await ExecuteAsync(enabled ? "INSERT OR IGNORE INTO enrolled(id) VALUES($id);" : "DELETE FROM enrolled WHERE id=$id;", ct, ("$id", id.ToString()));
    }

    public async Task<IReadOnlyList<string>> GetControllersAsync(CancellationToken ct) => await QueryAsync(
        "SELECT sid FROM controllers;", row => row.GetString(0), ct);

    public async Task<bool> IsControllerAsync(string sid, CancellationToken ct) => (await GetControllersAsync(ct)).Contains(sid, StringComparer.Ordinal);

    public Task SetControllerAsync(string sid, bool enabled, CancellationToken ct)
    {
        _ = new System.Security.Principal.SecurityIdentifier(sid);
        return ExecuteAsync(enabled ? "INSERT OR IGNORE INTO controllers(sid) VALUES($sid);" : "DELETE FROM controllers WHERE sid=$sid;", ct, ("$sid", sid));
    }

    public async Task<Guid?> GetSelectedProfileAsync(CancellationToken ct)
    {
        var values = await QueryAsync("SELECT value FROM settings WHERE key='selected';", row => row.GetString(0), ct);
        return values.Count == 0 || values[0].Length == 0 ? null : Guid.Parse(values[0]);
    }

    public Task SetSelectedProfileAsync(Guid? id, CancellationToken ct) => ExecuteAsync(
        "INSERT INTO settings(key,value) VALUES('selected',$id) ON CONFLICT(key) DO UPDATE SET value=$id;", ct, ("$id", id?.ToString() ?? ""));

    public async Task<PendingTransaction?> ReadPendingAsync(CancellationToken ct)
    {
        var rows = await QueryAsync("SELECT json FROM pending WHERE singleton=1;",
            row => JsonSerializer.Deserialize<PendingTransaction>(row.GetString(0), JsonOptions)
                ?? throw new InvalidDataException("Corrupt rollback journal."), ct);
        return rows.SingleOrDefault();
    }

    public async Task WritePendingAsync(PendingTransaction transaction, CancellationToken ct)
    {
        try
        {
            await ExecuteAsync("INSERT INTO pending(singleton,json) VALUES(1,$json);", ct,
                ("$json", JsonSerializer.Serialize(transaction, JsonOptions)));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("An unresolved rollback journal already exists.", ex); }
    }

    public Task ClearPendingAsync(CancellationToken ct) => ExecuteAsync("DELETE FROM pending WHERE singleton=1;", ct);

    public Task AppendHistoryAsync(HistoryPoint point, CancellationToken ct) => ExecuteAsync(
        "INSERT INTO history(timestamp,adapter,received,sent,latency,ipv4,ipv6) VALUES($time,$id,$rx,$tx,$latency,$v4,$v6);", ct,
        ("$time", point.Timestamp.ToUnixTimeMilliseconds()), ("$id", point.AdapterId.ToString()),
        ("$rx", point.ReceivedBytes), ("$tx", point.SentBytes), ("$latency", point.LatencyMs),
        ("$v4", point.IPv4Healthy ? 1 : 0), ("$v6", point.IPv6Healthy ? 1 : 0));

    public async Task<IReadOnlyList<HistoryPoint>> GetHistoryAsync(int limit, CancellationToken ct) => await QueryAsync(
        "SELECT timestamp,adapter,received,sent,latency,ipv4,ipv6 FROM history ORDER BY timestamp DESC,sequence DESC LIMIT $limit;",
        row => new HistoryPoint(DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(0)), Guid.Parse(row.GetString(1)),
            row.GetInt64(2), row.GetInt64(3), row.IsDBNull(4) ? null : row.GetDouble(4), row.GetBoolean(5), row.GetBoolean(6)),
        ct, ("$limit", Math.Clamp(limit, 1, 5000)));

    public Task PruneHistoryAsync(DateTimeOffset cutoff, int maxRows, CancellationToken ct) => ExecuteAsync(
        "DELETE FROM history WHERE timestamp<$cutoff; DELETE FROM history WHERE sequence NOT IN (SELECT sequence FROM history ORDER BY sequence DESC LIMIT $max);", ct,
        ("$cutoff", cutoff.ToUnixTimeMilliseconds()), ("$max", Math.Clamp(maxRows, 1, 1000000)));
}
