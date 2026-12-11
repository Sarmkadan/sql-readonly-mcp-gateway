using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// PostgreSQL: every session runs inside BEGIN READ ONLY with a local statement_timeout.
/// Cost is the planner's "Total Cost" from EXPLAIN (FORMAT JSON).
/// </summary>
public sealed class PostgresDialectAdapter : IDialectAdapter
{
    private readonly string _defaultSchema;

    /// <param name="defaultSchema">Schema placed on the session search_path, so unqualified names resolve where the policy expects.</param>
    public PostgresDialectAdapter(string defaultSchema = "public")
    {
        _defaultSchema = defaultSchema;
    }

    public SqlDialect Dialect => SqlDialect.Postgres;

    public async Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(WithApplicationName(connectionString));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var cmd = new NpgsqlCommand(BuildSessionSql(timeoutSeconds, _defaultSchema), connection, tx))
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ReadOnlySession(connection, tx, timeoutSeconds);
    }

    public async Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.table_schema, c.table_name, c.column_name, c.data_type,
                   col_description(format('%I.%I', c.table_schema, c.table_name)::regclass::oid, c.ordinal_position::int)
            FROM information_schema.columns c
            WHERE c.table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY c.table_schema, c.table_name, c.ordinal_position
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
        using var cmd = session.CreateCommand("EXPLAIN (FORMAT JSON) " + sql);
        var json = Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? "[]";
        return new QueryPlan(ParseTotalCost(json), json);
    }

    internal static string BuildSessionSql(int timeoutSeconds) => BuildSessionSql(timeoutSeconds, "public");

    /// <summary>
    /// Clamps to int.MaxValue milliseconds because PostgreSQL rejects larger values for these settings.
    /// standard_conforming_strings is pinned on so backslashes inside '...' literals match the tokenizer.
    /// </summary>
    internal static string BuildSessionSql(int timeoutSeconds, string defaultSchema)
    {
        const long maxMilliseconds = int.MaxValue;
        const long idleGraceMilliseconds = 5000;
        var timeoutMs = Math.Min(checked((long)timeoutSeconds * 1000), maxMilliseconds);
        var idleMs = Math.Min(checked(timeoutMs + idleGraceMilliseconds), maxMilliseconds);
        return FormattableString.Invariant($"SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = {timeoutMs}; SET LOCAL lock_timeout = {timeoutMs}; SET LOCAL idle_in_transaction_session_timeout = {idleMs}; SET LOCAL standard_conforming_strings = on; SET LOCAL search_path = {Quote(defaultSchema)};");
    }

    /// <summary>Adds Application Name=sql-readonly-mcp-gateway unless the connection string already sets one.</summary>
    internal static string WithApplicationName(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = "sql-readonly-mcp-gateway";
        }

        return builder.ConnectionString;
    }

    internal static double ParseTotalCost(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement[0].GetProperty("Plan").GetProperty("Total Cost").GetDouble();
        }
        catch (Exception ex) when (ex is JsonException or IndexOutOfRangeException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException(
                "Could not read the query plan cost from PostgreSQL; the query was not run because maxCost is enabled.",
                ex);
        }
    }

    public string QuoteIdentifier(string identifier) => Quote(identifier);

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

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
