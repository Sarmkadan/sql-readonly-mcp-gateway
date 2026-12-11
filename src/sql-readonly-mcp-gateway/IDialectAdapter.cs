using System.Data.Common;

namespace SqlReadonlyMcpGateway;

public sealed record QueryPlan(double Cost, string Text);

/// <summary>
/// Engine-specific behaviour: how to open a read-only session, read the catalog, and estimate cost.
/// </summary>
public interface IDialectAdapter
{
    SqlDialect Dialect { get; }

    /// <summary>Opens a connection already placed in a read-only transaction or session.</summary>
    Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken);

    Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken);

    Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken);

    string QuoteIdentifier(string identifier);

    string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows);

    /// <summary>
    /// Wraps a SELECT so the engine produces at most <paramref name="maxRows"/> + 1 rows (the extra row signals a hit).
    /// Returns null when the statement cannot be wrapped safely on this dialect; callers then run the original text.
    /// </summary>
    string? WrapWithLimit(string sql, int maxRows);
}

/// <summary>
/// A connection plus the transaction that keeps it read-only. Disposal always rolls back.
/// </summary>
public sealed class ReadOnlySession : IAsyncDisposable
{
    public ReadOnlySession(DbConnection connection, DbTransaction? transaction, int timeoutSeconds, Action? interrupt = null)
    {
        Connection = connection;
        Transaction = transaction;
        TimeoutSeconds = timeoutSeconds;
        Interrupt = interrupt;
    }

    public DbConnection Connection { get; }

    public DbTransaction? Transaction { get; }

    public int TimeoutSeconds { get; }

    /// <summary>Aborts the running statement; used when the engine ignores command timeouts.</summary>
    public Action? Interrupt { get; }

    public DbCommand CreateCommand(string sql)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = Transaction;
        cmd.CommandTimeout = TimeoutSeconds;
        return cmd;
    }

    public async ValueTask DisposeAsync()
    {
        if (Transaction is not null)
        {
            try
            {
                await Transaction.RollbackAsync().ConfigureAwait(false);
            }
            catch (DbException)
            {
                // The connection may already be broken; disposal below releases it either way.
            }
            catch (InvalidOperationException)
            {
                // Transaction already completed.
            }

            await Transaction.DisposeAsync().ConfigureAwait(false);
        }

        await Connection.DisposeAsync().ConfigureAwait(false);
    }

    public static IDialectAdapter AdapterFor(SqlDialect dialect, string defaultSchema = "public") => dialect switch
    {
        SqlDialect.Postgres => new PostgresDialectAdapter(defaultSchema),
        SqlDialect.SqlServer => new SqlServerDialectAdapter(),
        _ => new SqliteDialectAdapter(),
    };
}
