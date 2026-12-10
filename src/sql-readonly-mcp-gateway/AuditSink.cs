using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway;

public sealed record AuditEntry(
    DateTimeOffset Timestamp,
    string Tool,
    string? Sql,
    string Outcome,
    string? Reason,
    int RowCount,
    long DurationMs);

public interface IAuditSink
{
    Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default);
}

public sealed class NullAuditSink : IAuditSink
{
    public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Appends one JSON object per line; safe for concurrent callers within the process.</summary>
public sealed class JsonlAuditSink : IAuditSink, IDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonlAuditSink(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(entry, Options) + "\n";
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_path, line, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

/// <summary>Stores audit entries in a separate SQLite file (never the audited database).</summary>
public sealed class SqliteAuditSink : IAuditSink, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public SqliteAuditSink(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Pooling = false }.ToString();
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (!_initialized)
            {
                using var create = conn.CreateCommand();
                create.CommandText = """
                    CREATE TABLE IF NOT EXISTS audit (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts TEXT NOT NULL, tool TEXT NOT NULL, sql TEXT, outcome TEXT NOT NULL,
                        reason TEXT, row_count INTEGER NOT NULL, duration_ms INTEGER NOT NULL)
                    """;
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO audit (ts, tool, sql, outcome, reason, row_count, duration_ms) VALUES ($ts, $tool, $sql, $outcome, $reason, $rows, $ms)";
            cmd.Parameters.AddWithValue("$ts", entry.Timestamp.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$tool", entry.Tool);
            cmd.Parameters.AddWithValue("$sql", (object?)entry.Sql ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$outcome", entry.Outcome);
            cmd.Parameters.AddWithValue("$reason", (object?)entry.Reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rows", entry.RowCount);
            cmd.Parameters.AddWithValue("$ms", entry.DurationMs);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    public static IAuditSink Create(AuditOptions options) => options.Kind switch
    {
        AuditKind.Jsonl => new JsonlAuditSink(options.Path),
        AuditKind.Sqlite => new SqliteAuditSink(options.Path),
        _ => new NullAuditSink(),
    };
}
