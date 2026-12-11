using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// Orchestrates guard, cost check, read-only execution, column filtering, masking, shaping and auditing.
/// Every public method returns text suitable for an MCP tool response and never throws for user errors.
/// </summary>
public sealed class GatewayService : IDisposable
{
    private readonly PolicyProvider _policies;
    private readonly IAuditSink _audit;
    private readonly Func<SqlPolicy, IDialectAdapter> _adapterFactory;
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private CatalogEntry? _catalogEntry;
    private volatile string? _auditError;

    public GatewayService(PolicyProvider policies, IAuditSink audit, Func<SqlDialect, IDialectAdapter>? adapterFactory = null)
    {
        _policies = policies;
        _audit = audit;
        _adapterFactory = p => new SanitizingDialectAdapter(
            adapterFactory?.Invoke(p.Dialect) ?? ReadOnlySession.AdapterFor(p.Dialect, p.DefaultSchema),
            Diagnostics);
    }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Receives unredacted connection failure details. Defaults to stderr, because stdout carries the MCP stream.</summary>
    internal Action<string> Diagnostics { get; init; } = message => Console.Error.WriteLine(message);

    public async Task<string> RunQueryAsync(string sql, ResultFormat format = ResultFormat.Markdown, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        return await ExecuteAsync("run_query", sql, policy, format, policy.MaxRows, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> SampleRowsAsync(string table, int rows = 10, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        var sw = Stopwatch.StartNew();
        var parts = SplitName(table, policy);
        if (parts is null)
        {
            var shown = table.Length > 80 ? table[..80] : table;
            return await RejectAsync("sample_rows", table, $"'{shown}' is not a valid table name; use table or schema.table.", sw, CancellationToken.None).ConfigureAwait(false);
        }

        var (schema, name) = parts.Value;
        var rule = policy.FindTable(schema, name);
        if (rule is null)
        {
            return await RejectAsync("sample_rows", table, $"Table '{schema}.{name}' is not allowed by policy.", sw, cancellationToken).ConfigureAwait(false);
        }

        SchemaCatalog catalog;
        try
        {
            catalog = await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            await AuditAsync("sample_rows", table, "error", ex.Message, 0, sw, CancellationToken.None).ConfigureAwait(false);
            return $"Error: could not read the schema: {ex.Message}";
        }

        var allColumns = catalog.ColumnsOf(schema, name);
        var columns = allColumns.Where(c => rule.IsColumnAllowed(c.Column)).Select(c => c.Column).ToList();
        if (columns.Count == 0)
        {
            var error = allColumns.Count == 0
                ? $"Error: table '{schema}.{name}' is listed in the policy but was not found in the database."
                : $"Error: table '{schema}.{name}' has no permitted columns.";
            await AuditAsync("sample_rows", table, "error", error, 0, sw, CancellationToken.None).ConfigureAwait(false);
            return error;
        }

        var limit = Math.Clamp(rows, 1, policy.MaxRows);
        var sql = _adapterFactory(policy).BuildSampleQuery(schema, name, columns, limit);
        return await ExecuteAsync("sample_rows", sql, policy, ResultFormat.Markdown, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ExplainQueryAsync(string sql, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        var sw = Stopwatch.StartNew();
        try
        {
            var catalog = await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false);
            var verdict = StatementGuard.Check(sql, policy, catalog);
            if (!verdict.Allowed)
            {
                return await RejectAsync("explain_query", sql, verdict.Reason!, sw, cancellationToken).ConfigureAwait(false);
            }

            var adapter = _adapterFactory(policy);
            await using var session = await adapter.OpenReadOnlyAsync(policy.ResolveConnectionString(), policy.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            var plan = await adapter.ExplainAsync(session, sql, cancellationToken).ConfigureAwait(false);
            await AuditAsync("explain_query", sql, "ok", null, 0, sw, CancellationToken.None).ConfigureAwait(false);
            var verdictLine = policy.MaxCost > 0
                ? plan.Cost > policy.MaxCost ? $"exceeds maxCost {policy.MaxCost.ToString(CultureInfo.InvariantCulture)}; run_query would reject it" : $"within maxCost {policy.MaxCost.ToString(CultureInfo.InvariantCulture)}"
                : "cost ceiling disabled";

            var maxChars = Math.Max(400, policy.TokenBudget * 4 - 200);
            var planText = plan.Text;
            var note = string.Empty;
            if (planText.Length > maxChars)
            {
                var kept = maxChars;
                if (char.IsHighSurrogate(planText[kept - 1]))
                {
                    kept--;
                }

                note = $"> Note: plan truncated to {kept} of {plan.Text.Length} characters to fit the token budget of {policy.TokenBudget}\n";
                planText = planText[..kept];
            }

            // A run of three or more backticks in the plan (e.g. a string literal from the SQL) would close the fence early.
            planText = Regex.Replace(planText, "`{3,}", "'''");
            return $"Estimated cost: {plan.Cost.ToString("0.##", CultureInfo.InvariantCulture)} ({verdictLine})\n\n```\n{planText}\n```\n{note}";
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException or System.Xml.XmlException or FormatException or KeyNotFoundException)
        {
            await AuditAsync("explain_query", sql, "error", ex.Message, 0, sw, CancellationToken.None).ConfigureAwait(false);
            return $"Error: {ex.Message}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AuditAsync("explain_query", sql, "cancelled", "Cancelled by the client.", 0, sw, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string> DescribeSchemaAsync(string? tableFilter = null, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        SchemaCatalog catalog;
        try
        {
            catalog = (await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false)).FilterBy(policy);
        }
        catch (DbException ex)
        {
            return $"Error: could not read the schema: {ex.Message}";
        }

        var groups = catalog.Columns
            .Where(c => string.IsNullOrWhiteSpace(tableFilter) || c.Table.Contains(tableFilter, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => (c.Schema, c.Table))
            .ToList();
        if (groups.Count == 0)
        {
            return WithAuditNote("No permitted tables match.");
        }

        var sections = new List<(string Name, string Text)>(groups.Count);
        foreach (var g in groups)
        {
            var rule = policy.FindTable(g.Key.Schema, g.Key.Table)!;
            var name = $"{Cell(g.Key.Schema)}.{Cell(g.Key.Table)}";
            var section = new StringBuilder();
            section.Append("## ").Append(name).Append('\n');
            section.Append("| column | type | masked | comment |\n|---|---|---|---|\n");
            foreach (var c in g)
            {
                section.Append("| ").Append(Cell(c.Column)).Append(" | ").Append(Cell(c.DataType)).Append(" | ")
                    .Append(rule.IsMasked(c.Column) ? "yes" : "").Append(" | ").Append(Cell(c.Comment)).Append(" |\n");
            }

            section.Append('\n');
            sections.Add((name, section.ToString()));
        }

        // Whole table sections are emitted while they fit with the omitted-tables note and the Limits line.
        var budget = policy.TokenBudget;
        var budgetChars = budget * 4;
        var limits = LimitsLine(policy);
        var emitted = 0;
        var used = 0;
        while (emitted < sections.Count)
        {
            var trailer = limits.Length + OmittedTablesNote(sections, emitted + 1, budget).Length;
            if (emitted > 0 && used + sections[emitted].Text.Length + trailer > budgetChars)
            {
                break;
            }

            used += sections[emitted].Text.Length;
            emitted++;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < emitted; i++)
        {
            sb.Append(sections[i].Text);
        }

        sb.Append(OmittedTablesNote(sections, emitted, budget));
        sb.Append(limits);
        return WithAuditNote(sb.ToString());
    }

    private static string LimitsLine(SqlPolicy policy) =>
        $"Limits: maxRows={policy.MaxRows}, timeout={policy.TimeoutSeconds}s" +
        (policy.MaxCost > 0 ? $", maxCost={policy.MaxCost.ToString(CultureInfo.InvariantCulture)}" : string.Empty) + "\n";

    /// <summary>Names the sections from <paramref name="from"/> onwards that did not fit the budget; empty when none are left out.</summary>
    private static string OmittedTablesNote(List<(string Name, string Text)> sections, int from, int budget)
    {
        var omitted = sections.Count - from;
        if (omitted <= 0)
        {
            return string.Empty;
        }

        const int maxNames = 40;
        var names = string.Join(", ", sections.Skip(from).Take(maxNames).Select(s => s.Name));
        if (omitted > maxNames)
        {
            names += ", ...";
        }

        return $"> Note: {omitted} more tables omitted to fit the token budget of {budget}: {names}. Call describe_schema with the table parameter to see them.\n";
    }

    public async Task<string> FindColumnsAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        SchemaCatalog catalog;
        try
        {
            catalog = (await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false)).FilterBy(policy);
        }
        catch (DbException ex)
        {
            return $"Error: could not read the schema: {ex.Message}";
        }

        var matches = FuzzyMatcher.Find(catalog.Columns, query, Math.Clamp(limit, 1, 100));
        if (matches.Count == 0)
        {
            var echoed = Cell(query.Length > 80 ? query[..80] : query);
            return $"No permitted columns match '{echoed}'.";
        }

        var sb = new StringBuilder("| table | column | type | score | comment |\n|---|---|---|---|---|\n");
        foreach (var m in matches)
        {
            sb.Append("| ").Append(Cell(m.Column.Schema)).Append('.').Append(Cell(m.Column.Table)).Append(" | ").Append(Cell(m.Column.Column))
                .Append(" | ").Append(Cell(m.Column.DataType)).Append(" | ").Append(m.Score.ToString("0.00", CultureInfo.InvariantCulture))
                .Append(" | ").Append(Cell(m.Column.Comment)).Append(" |\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Makes catalog text safe for one markdown table cell: escapes backslashes and pipes, drops carriage returns,
    /// turns other control characters (line breaks, tabs) into spaces, and cuts the output to 200 characters plus "..."
    /// when it is longer. Null becomes an empty cell.
    /// </summary>
    private static string Cell(string? text)
    {
        if (text is null)
        {
            return string.Empty;
        }

        const int maxLength = 200;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (ch == '\r')
            {
                continue;
            }

            var escape = ch switch
            {
                '\\' => @"\\",
                '|' => @"\|",
                _ => null,
            };
            if (sb.Length + (escape?.Length ?? 1) > maxLength)
            {
                return sb.Append("...").ToString();
            }

            if (escape is not null)
            {
                sb.Append(escape);
            }
            else
            {
                sb.Append(char.IsControl(ch) ? ' ' : ch);
            }
        }

        return sb.ToString();
    }

    /// <summary>Runs a statement and returns the filtered, masked result (no shaping). Exposed for tests and embedding.</summary>
    public async Task<QueryResult> QueryAsync(string sql, CancellationToken cancellationToken = default)
    {
        var policy = _policies.Current;
        var catalog = await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false);
        var verdict = StatementGuard.Check(sql, policy, catalog);
        if (!verdict.Allowed)
        {
            throw new QueryRejectedException(verdict.Reason!);
        }

        return await RunCheckedAsync(sql, policy, catalog, verdict, policy.MaxRows, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ExecuteAsync(string tool, string sql, SqlPolicy policy, ResultFormat format, int maxRows, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var catalog = await GetCatalogAsync(policy, cancellationToken).ConfigureAwait(false);
            var verdict = StatementGuard.Check(sql, policy, catalog);
            if (!verdict.Allowed)
            {
                return await RejectAsync(tool, sql, verdict.Reason!, sw, CancellationToken.None).ConfigureAwait(false);
            }

            var result = await RunCheckedAsync(sql, policy, catalog, verdict, maxRows, cancellationToken).ConfigureAwait(false);
            await AuditAsync(tool, sql, "ok", null, result.Rows.Count, sw, CancellationToken.None).ConfigureAwait(false);
            return ResultShaper.Shape(result, format, policy.TokenBudget);
        }
        catch (QueryRejectedException ex)
        {
            return await RejectAsync(tool, sql, ex.Message, sw, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException)
        {
            await AuditAsync(tool, sql, "error", ex.Message, 0, sw, CancellationToken.None).ConfigureAwait(false);
            return $"Error: {ex.Message}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AuditAsync(tool, sql, "cancelled", "Cancelled by the client.", 0, sw, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await AuditAsync(tool, sql, "error", $"{ex.GetType().Name}: {ex.Message}", 0, sw, CancellationToken.None).ConfigureAwait(false);
            return $"Error: the query failed unexpectedly ({ex.GetType().Name}).";
        }
    }

    private async Task<QueryResult> RunCheckedAsync(string sql, SqlPolicy policy, SchemaCatalog catalog, GuardResult verdict, int maxRows, CancellationToken cancellationToken)
    {
        var adapter = _adapterFactory(policy);
        await using var session = await adapter.OpenReadOnlyAsync(policy.ResolveConnectionString(), policy.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
        var executed = PushDownLimit(adapter, sql, policy, catalog, maxRows);
        if (policy.MaxCost > 0)
        {
            var plan = await adapter.ExplainAsync(session, executed, cancellationToken).ConfigureAwait(false);
            if (plan.Cost > policy.MaxCost)
            {
                throw new QueryRejectedException(
                    $"Estimated cost {plan.Cost.ToString("0.##", CultureInfo.InvariantCulture)} exceeds maxCost {policy.MaxCost.ToString(CultureInfo.InvariantCulture)}.");
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));
        using var registration = timeout.Token.Register(() => session.Interrupt?.Invoke());
        try
        {
            using var cmd = session.CreateCommand(executed);
            using var reader = await cmd.ExecuteReaderAsync(timeout.Token).ConfigureAwait(false);
            var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var (keep, mask) = ResolveColumns(names, policy, catalog, verdict);
            var rows = new List<object?[]>();
            var limitHit = false;
            while (await reader.ReadAsync(timeout.Token).ConfigureAwait(false))
            {
                if (rows.Count == maxRows)
                {
                    limitHit = true;
                    break;
                }

                var row = new object?[keep.Count];
                for (var k = 0; k < keep.Count; k++)
                {
                    var ordinal = keep[k];
                    var value = reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
                    row[k] = mask[k] && value is not null ? policy.MaskValue : value;
                }

                rows.Add(row);
            }

            if (limitHit)
            {
                // Stop the engine before the reader is disposed; otherwise SQL Server drains the remaining rows on close.
                cmd.Cancel();
            }

            return new QueryResult(keep.Select(o => names[o]).ToList(), rows, limitHit, maxRows);
        }
        catch (Exception ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && ex is DbException or OperationCanceledException)
        {
            throw new TimeoutException($"Query exceeded the timeout of {policy.TimeoutSeconds}s and was cancelled.", ex);
        }
    }

    /// <summary>
    /// Returns the wrapped statement only when it still passes the guard; masking and column allowlists are
    /// enforced on the unwrapped shape, so anything the guard refuses in the wrapper runs as the original text.
    /// </summary>
    private static string PushDownLimit(IDialectAdapter adapter, string sql, SqlPolicy policy, SchemaCatalog catalog, int maxRows)
    {
        var wrapped = adapter.WrapWithLimit(sql, maxRows);
        return wrapped is not null && StatementGuard.Check(wrapped, policy, catalog).Allowed ? wrapped : sql;
    }

    /// <summary>Post-query defence: drops denied columns and flags masked ones by result column name.</summary>
    private static (List<int> Keep, List<bool> Mask) ResolveColumns(List<string> names, SqlPolicy policy, SchemaCatalog catalog, GuardResult verdict)
    {
        var rules = verdict.Tables
            .Select(t => (Schema: t.Schema ?? policy.DefaultSchema, Rule: policy.FindTable(t.Schema, t.Table)))
            .Where(x => x.Rule is not null)
            .ToList();
        var keep = new List<int>();
        var mask = new List<bool>();
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            var owners = rules.Where(r => catalog.ColumnsOf(r.Schema, r.Rule!.Name).Any(c => SqlPolicy.Eq(c.Column, name))).ToList();
            if (owners.Count > 0 && owners.All(o => !o.Rule!.IsColumnAllowed(name)))
            {
                continue;
            }

            keep.Add(i);
            mask.Add(rules.Any(r => r.Rule!.IsMasked(name)));
        }

        return (keep, mask);
    }

    /// <summary>
    /// Returns the catalog loaded under <paramref name="policy"/>. Reuses the cached entry while it belongs to the same
    /// policy instance and has not outlived <see cref="SqlPolicy.CatalogTtlSeconds"/>; a refresh failure propagates.
    /// </summary>
    private async Task<SchemaCatalog> GetCatalogAsync(SqlPolicy policy, CancellationToken cancellationToken)
    {
        if (UsableEntry(Volatile.Read(ref _catalogEntry), policy) is { } fresh)
        {
            return fresh.Catalog;
        }

        await _catalogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (UsableEntry(Volatile.Read(ref _catalogEntry), policy) is { } again)
            {
                return again.Catalog;
            }

            var loadedAt = Clock.GetTimestamp();
            var adapter = _adapterFactory(policy);
            await using var session = await adapter.OpenReadOnlyAsync(policy.ResolveConnectionString(), policy.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            var catalog = new SchemaCatalog(await adapter.LoadCatalogAsync(session, cancellationToken).ConfigureAwait(false));
            Volatile.Write(ref _catalogEntry, new CatalogEntry(policy, catalog, loadedAt));
            return catalog;
        }
        finally
        {
            _catalogGate.Release();
        }
    }

    private CatalogEntry? UsableEntry(CatalogEntry? entry, SqlPolicy policy)
    {
        if (entry is null || !ReferenceEquals(entry.Policy, policy))
        {
            return null;
        }

        var ttl = policy.CatalogTtlSeconds;
        return ttl > 0 && Clock.GetElapsedTime(entry.LoadedTimestamp) >= TimeSpan.FromSeconds(ttl) ? null : entry;
    }

    public void Dispose() => _catalogGate.Dispose();

    /// <summary>
    /// Parses <c>name</c> or <c>schema.name</c> into its parts, accepting bare, quoted or bracketed identifiers.
    /// Returns null for empty input, three-part names, or anything that is not exactly one or two identifiers.
    /// </summary>
    private static (string Schema, string Name)? SplitName(string table, SqlPolicy policy)
    {
        List<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(table.Trim(), policy.Dialect);
        }
        catch (SqlSyntaxException)
        {
            return null;
        }

        return tokens switch
        {
            [var name] when name.IsIdentifier => (policy.DefaultSchema, name.Text),
            [var schema, var dot, var name] when schema.IsIdentifier && dot.IsSymbol(".") && name.IsIdentifier => (schema.Text, name.Text),
            _ => null,
        };
    }

    private async Task<string> RejectAsync(string tool, string sql, string reason, Stopwatch sw, CancellationToken cancellationToken)
    {
        await AuditAsync(tool, sql, "rejected", reason, 0, sw, cancellationToken).ConfigureAwait(false);
        return $"Rejected: {reason}";
    }

    /// <summary>Writes the audit entry. A failed write is reported on stderr and flagged in describe_schema; it never fails the tool call.</summary>
    private async Task AuditAsync(string tool, string? sql, string outcome, string? reason, int rows, Stopwatch sw, CancellationToken cancellationToken)
    {
        try
        {
            await _audit.WriteAsync(new AuditEntry(DateTimeOffset.UtcNow, tool, sql, outcome, reason, rows, sw.ElapsedMilliseconds), cancellationToken).ConfigureAwait(false);
            _auditError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _auditError = ex.GetType().Name;
            await Console.Error.WriteLineAsync($"sql-readonly-mcp-gateway: audit write failed: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
        }
    }

    private string WithAuditNote(string text) =>
        _auditError is null
            ? text
            : $"{text}\nAudit unavailable: the last audit write failed ({_auditError}); queries still run but are not logged. See server stderr.\n";
}

/// <summary>An immutable cached catalog, tied to the policy instance it was loaded under and its load time in <see cref="TimeProvider"/> ticks.</summary>
internal sealed record CatalogEntry(SqlPolicy Policy, SchemaCatalog Catalog, long LoadedTimestamp);

public sealed class QueryRejectedException : Exception
{
    public QueryRejectedException(string message)
        : base(message)
    {
    }

    public QueryRejectedException()
    {
    }

    public QueryRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
