using System.Data.Common;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// Keeps connection details out of tool responses: when opening a session fails, the driver message (which can name
/// the user, host, port or server) is sent to <see cref="GatewayService.Diagnostics"/> and the caller gets a
/// <see cref="DatabaseUnavailableException"/> with a generic message. Everything else delegates unchanged.
/// </summary>
internal sealed class SanitizingDialectAdapter(IDialectAdapter inner, Action<string> diagnostics) : IDialectAdapter
{
    public SqlDialect Dialect => inner.Dialect;

    public async Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or ArgumentException)
        {
            diagnostics($"sql-readonly-mcp-gateway: database connection failed: {ex}");
            var sqlState = (ex as DbException)?.SqlState;
            var summary = string.IsNullOrEmpty(sqlState) ? "Database connection failed" : $"Database connection failed (SQLSTATE {sqlState})";
            throw new DatabaseUnavailableException($"{summary}. Details are in the gateway log, not shown here.", ex);
        }
    }

    public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
        inner.LoadCatalogAsync(session, cancellationToken);

    public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
        inner.ExplainAsync(session, sql, cancellationToken);

    public string QuoteIdentifier(string identifier) => inner.QuoteIdentifier(identifier);

    public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
        inner.BuildSampleQuery(schema, table, columns, rows);

    public string? WrapWithLimit(string sql, int maxRows) => inner.WrapWithLimit(sql, maxRows);
}

/// <summary>Raised when the gateway cannot open a database session; its message is safe to show to the agent.</summary>
public sealed class DatabaseUnavailableException : DbException
{
    public DatabaseUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
