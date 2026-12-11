using System.Data;
using System.Globalization;
using System.Xml;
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
        // SqlConnectionStringBuilder reports every known keyword as present (with its default), so check the raw keys instead.
        var userKeys = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        if (!userKeys.ContainsKey("Application Name") && !userKeys.ContainsKey("App"))
        {
            builder.ApplicationName = "sql-readonly-mcp-gateway";
        }

        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        using (var cmd = new SqlCommand(BuildSessionSql(timeoutSeconds), connection, tx))
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ReadOnlySession(connection, tx, timeoutSeconds);
    }

    /// <summary>Clamps to int.MaxValue milliseconds, the largest value LOCK_TIMEOUT accepts.</summary>
    internal static string BuildSessionSql(int timeoutSeconds)
    {
        var lockMs = Math.Min(checked((long)timeoutSeconds * 1000), int.MaxValue);
        return FormattableString.Invariant($"SET LOCK_TIMEOUT {lockMs}; SET NOCOUNT ON; SET XACT_ABORT ON;");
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
        const string message = "Could not read the query plan cost from SQL Server; the query was not run because maxCost is enabled.";
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new InvalidOperationException(message);
        }

        try
        {
            var costs = XDocument.Parse(xml)
                .Descendants()
                .Select(e => e.Attribute("StatementSubTreeCost")?.Value)
                .Where(v => v is not null)
                .Select(v => double.Parse(v!, CultureInfo.InvariantCulture))
                .ToList();
            if (costs.Count == 0)
            {
                throw new InvalidOperationException(message);
            }

            return costs.Max();
        }
        catch (Exception ex) when (ex is XmlException or FormatException)
        {
            throw new InvalidOperationException(message, ex);
        }
    }

    public string QuoteIdentifier(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
        $"SELECT TOP {rows.ToString(CultureInfo.InvariantCulture)} {string.Join(", ", columns.Select(QuoteIdentifier))} FROM {QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";

    /// <summary>
    /// Derived-table rules: no CTEs, no FOR/OPTION clauses, and an ORDER BY needs TOP or OFFSET (appended as OFFSET 0 ROWS).
    /// Every select-list item must have a unique name, otherwise SQL Server rejects the derived table.
    /// </summary>
    public string? WrapWithLimit(string sql, int maxRows)
    {
        if (maxRows < 1 || maxRows == int.MaxValue)
        {
            return null;
        }

        var body = sql.TrimEnd().TrimEnd(';').TrimEnd();
        List<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(body, SqlDialect.SqlServer);
        }
        catch (SqlSyntaxException)
        {
            return null;
        }

        if (tokens.Count == 0 || !tokens[0].IsWord("SELECT"))
        {
            return null;
        }

        var depth = 0;
        var hasOrderBy = false;
        var hasPaging = false;
        foreach (var token in tokens)
        {
            if (token.IsSymbol("("))
            {
                depth++;
            }
            else if (token.IsSymbol(")"))
            {
                depth--;
            }
            else if (depth == 0)
            {
                hasOrderBy |= token.IsWord("ORDER");
                hasPaging |= token.IsWord("OFFSET") || token.IsWord("FETCH");
                if (token.IsWord("FOR") || token.IsWord("OPTION") || token.IsWord("UNION") || token.IsWord("EXCEPT") || token.IsWord("INTERSECT"))
                {
                    return null;
                }
            }
        }

        if (!HasUniqueSelectListNames(tokens))
        {
            return null;
        }

        var inner = hasOrderBy && !hasPaging ? body + "\nOFFSET 0 ROWS" : body;
        return $"SELECT TOP ({(maxRows + 1).ToString(CultureInfo.InvariantCulture)}) * FROM (\n{inner}\n) AS _q";
    }

    /// <summary>True only for a flat select list where every item is an explicit alias or a plain column reference, all distinct.</summary>
    private static bool HasUniqueSelectListNames(List<SqlToken> tokens)
    {
        var i = 1;
        if (i < tokens.Count && (tokens[i].IsWord("DISTINCT") || tokens[i].IsWord("ALL")))
        {
            i++;
        }

        if (i < tokens.Count && tokens[i].IsWord("TOP"))
        {
            i++;
            if (i < tokens.Count && tokens[i].IsSymbol("("))
            {
                i = SkipParens(tokens, i);
            }
            else
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].IsWord("PERCENT"))
            {
                i++;
            }

            if (i + 1 < tokens.Count && tokens[i].IsWord("WITH") && tokens[i + 1].IsWord("TIES"))
            {
                i += 2;
            }
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemStart = i;
        var depth = 0;
        for (var k = i; k <= tokens.Count; k++)
        {
            var end = k == tokens.Count;
            var token = end ? default : tokens[k];
            if (!end && token.IsSymbol("("))
            {
                depth++;
                continue;
            }

            if (!end && token.IsSymbol(")"))
            {
                if (--depth < 0)
                {
                    return false;
                }

                continue;
            }

            if (!end && depth > 0)
            {
                continue;
            }

            if (end || token.IsSymbol(",") || token.IsWord("FROM") || token.IsWord("WHERE") || token.IsWord("GROUP")
                || token.IsWord("HAVING") || token.IsWord("ORDER"))
            {
                if (!TryGetColumnName(tokens, itemStart, k, out var name) || !names.Add(name))
                {
                    return false;
                }

                if (end || !token.IsSymbol(","))
                {
                    return true;
                }

                itemStart = k + 1;
            }
        }

        return false;
    }

    private static bool TryGetColumnName(List<SqlToken> tokens, int from, int to, out string name)
    {
        name = "";
        if (from >= to || tokens[to - 1].IsSymbol("*"))
        {
            return false;
        }

        var depth = 0;
        for (var k = from; k < to; k++)
        {
            if (tokens[k].IsSymbol("("))
            {
                depth++;
            }
            else if (tokens[k].IsSymbol(")"))
            {
                depth--;
            }
            else if (depth == 0 && tokens[k].IsWord("AS"))
            {
                if (k + 2 != to || !tokens[k + 1].IsIdentifier)
                {
                    return false;
                }

                name = tokens[k + 1].Text;
                return true;
            }
        }

        // Plain column reference: identifier, or identifier.identifier... with an odd token count.
        if ((to - from) % 2 == 0)
        {
            return false;
        }

        for (var k = from; k < to; k++)
        {
            var isNameSlot = (k - from) % 2 == 0;
            if (isNameSlot ? !tokens[k].IsIdentifier : !tokens[k].IsSymbol("."))
            {
                return false;
            }
        }

        name = tokens[to - 1].Text;
        return true;
    }

    private static int SkipParens(List<SqlToken> tokens, int open)
    {
        var depth = 0;
        for (var k = open; k < tokens.Count; k++)
        {
            if (tokens[k].IsSymbol("("))
            {
                depth++;
            }
            else if (tokens[k].IsSymbol(")") && --depth == 0)
            {
                return k + 1;
            }
        }

        return tokens.Count;
    }
}
