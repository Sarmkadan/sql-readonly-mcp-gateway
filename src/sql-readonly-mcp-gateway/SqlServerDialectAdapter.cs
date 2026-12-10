using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// SQL Server: connects with ApplicationIntent=ReadOnly and wraps every session in a transaction
/// that is always rolled back. Cost is the largest StatementSubTreeCost from SHOWPLAN_XML.
/// Pair it with a login that only has db_datareader for full defence in depth.
/// </summary>
public sealed class SqlServerDialectAdapter : IDialectAdapter
{
    public SqlDialect Dialect => SqlDialect.SqlServer;

    public async Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString) { ApplicationIntent = ApplicationIntent.ReadOnly };
        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        return new ReadOnlySession(connection, tx, timeoutSeconds);
    }

    public async Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT s.name, t.name, c.name, ty.name, CAST(ep.value AS nvarchar(4000))
            FROM sys.columns c
            JOIN sys.objects t ON t.object_id = c.object_id AND t.type IN ('U', 'V')
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.extended_properties ep
              ON ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description'
            ORDER BY s.name, t.name, c.column_id
            """;
        var result = new List<ColumnInfo>();
        using var cmd = session.CreateCommand(sql);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ColumnInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return result;
    }

    public async Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken)
    {
        using (var on = session.CreateCommand("SET SHOWPLAN_XML ON"))
        {
            await on.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var cmd = session.CreateCommand(sql);
            var xml = Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? "";
            return new QueryPlan(ParseSubtreeCost(xml), xml);
        }
        finally
        {
            using var off = session.CreateCommand("SET SHOWPLAN_XML OFF");
            await off.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static double ParseSubtreeCost(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return 0;
        }

        return XDocument.Parse(xml)
            .Descendants()
            .Select(e => e.Attribute("StatementSubTreeCost")?.Value)
            .Where(v => v is not null)
            .Select(v => double.Parse(v!, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();
    }

    public string QuoteIdentifier(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
        $"SELECT TOP {rows.ToString(CultureInfo.InvariantCulture)} {string.Join(", ", columns.Select(QuoteIdentifier))} FROM {QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";
}
