using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace ScreenAgent.Core.Infrastructure;

/// <summary>
/// Encrypted document store on SQLite. Every payload is serialized to JSON and sealed with DPAPI
/// (current-user scope) before it reaches disk, including transcripts, profile, jobs, KB documents
/// and the auto-type log.
/// </summary>
public sealed class DocumentStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string DatabasePath { get; }

    public DocumentStore(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        Initialize();
    }

    private void Initialize()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Documents (
                Kind TEXT NOT NULL,
                Id TEXT NOT NULL,
                Payload BLOB NOT NULL,
                UpdatedUtc TEXT NOT NULL,
                PRIMARY KEY (Kind, Id)
            );
            CREATE INDEX IF NOT EXISTS IX_Documents_Kind_Updated ON Documents(Kind, UpdatedUtc DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public async Task SaveAsync<T>(string kind, string id, T value, CancellationToken ct = default)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options);
        var sealedBytes = SecretProtector.ProtectBytes(json);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Documents(Kind, Id, Payload, UpdatedUtc) VALUES($kind, $id, $payload, $updated)
                ON CONFLICT(Kind, Id) DO UPDATE SET Payload = excluded.Payload, UpdatedUtc = excluded.UpdatedUtc;
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$payload", sealedBytes);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T?> LoadAsync<T>(string kind, string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Payload FROM Documents WHERE Kind = $kind AND Id = $id;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$id", id);
            var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is byte[] bytes ? Deserialize<T>(bytes) : default;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<T>> ListAsync<T>(string kind, CancellationToken ct = default)
    {
        var rows = new List<byte[]>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Payload FROM Documents WHERE Kind = $kind ORDER BY UpdatedUtc DESC;";
            cmd.Parameters.AddWithValue("$kind", kind);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((byte[])reader.GetValue(0));
        }
        finally
        {
            _gate.Release();
        }
        var list = new List<T>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                var item = Deserialize<T>(row);
                if (item is not null) list.Add(item);
            }
            catch (Exception)
            {
                // A record sealed by another Windows user cannot be decrypted; skip it without crashing.
            }
        }
        return list;
    }

    public async Task<bool> DeleteAsync(string kind, string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Documents WHERE Kind = $kind AND Id = $id;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$id", id);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> DeleteKindAsync(string kind, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Documents WHERE Kind = $kind;";
            cmd.Parameters.AddWithValue("$kind", kind);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CountAsync(string kind, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Documents WHERE Kind = $kind;";
            cmd.Parameters.AddWithValue("$kind", kind);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static T? Deserialize<T>(byte[] sealedBytes)
    {
        var json = SecretProtector.UnprotectBytes(sealedBytes);
        return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
    }

    public void Dispose()
    {
        _gate.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
