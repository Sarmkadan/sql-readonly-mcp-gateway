using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// SQLite: opens the file with Mode=ReadOnly, enables PRAGMA query_only, and interrupts long statements.
/// Cost is a relative heuristic derived from EXPLAIN QUERY PLAN (full scans weigh most).
/// </summary>
public sealed class SqliteDialectAdapter : IDialectAdapter
{
    public SqlDialect Dialect => SqlDialect.Sqlite;

    public async Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadOnly };
        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA query_only = ON;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var tx = connection.BeginTransaction(deferred: true);
        return new ReadOnlySession(connection, tx, timeoutSeconds, () => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
    }

    public async Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken)
    {
        var result = new List<ColumnInfo>();
        using var cmd = session.CreateCommand(
            "SELECT m.name, p.name, p.type FROM sqlite_master m JOIN pragma_table_xinfo(m.name) p " +
            "WHERE m.type IN ('table','view') AND m.name NOT LIKE 'sqlite_%' ORDER BY m.name, p.cid");
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var declaredType = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            result.Add(new ColumnInfo("main", reader.GetString(0), reader.GetString(1), declaredType, null));
        }

        return result;
    }

    public async Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken)
    {
        using var cmd = session.CreateCommand("EXPLAIN QUERY PLAN " + sql);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var text = new StringBuilder();
        double cost = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var detail = reader.GetString(reader.FieldCount - 1);
            text.AppendLine(detail);
            cost += EstimateStepCost(detail);
        }

        return new QueryPlan(cost, text.ToString().TrimEnd());
    }

    internal static double EstimateStepCost(string detail)
    {
        if (detail.StartsWith("SCAN", StringComparison.OrdinalIgnoreCase))
        {
            return detail.Contains("INDEX", StringComparison.OrdinalIgnoreCase) ? 20 : 100;
        }

        if (detail.StartsWith("SEARCH", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        return detail.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase) ? 50 : 1;
    }

    public string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
        $"SELECT {string.Join(", ", columns.Select(QuoteIdentifier))} FROM {QuoteIdentifier(schema)}.{QuoteIdentifier(table)} LIMIT {rows.ToString(CultureInfo.InvariantCulture)}";

    public string? WrapWithLimit(string sql, int maxRows)
    {
        if (maxRows < 1 || maxRows == int.MaxValue)
        {
            return null;
        }

        var body = sql.TrimEnd().TrimEnd(';').TrimEnd();
        return $"SELECT * FROM (\n{body}\n) AS _q LIMIT {(maxRows + 1).ToString(CultureInfo.InvariantCulture)}";
    }
}
