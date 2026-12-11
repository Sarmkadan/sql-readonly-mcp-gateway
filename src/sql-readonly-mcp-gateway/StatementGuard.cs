namespace SqlReadonlyMcpGateway;

public sealed record GuardResult(bool Allowed, string? Reason, IReadOnlyList<TableRef> Tables)
{
    public static GuardResult Reject(string reason) => new(false, reason, []);
}

/// <summary>
/// Parse-level gate in front of every query. Accepts exactly one SELECT or WITH ... SELECT statement
/// that touches only tables, columns and functions permitted by the <see cref="SqlPolicy"/>.
/// </summary>
public static class StatementGuard
{
    // IF, OPEN and CLOSE are deliberately not listed: they are common identifiers and function names (SQLite 3.48 has if()).
    private static readonly HashSet<string> ForbiddenKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "DROP", "CREATE", "ALTER", "TRUNCATE", "RENAME",
        "GRANT", "REVOKE", "DENY", "EXEC", "EXECUTE", "CALL", "DO", "COPY", "ATTACH", "DETACH", "PRAGMA",
        "VACUUM", "REINDEX", "ANALYZE", "INTO", "LOCK", "SET", "DECLARE", "BEGIN", "COMMIT", "ROLLBACK",
        "SAVEPOINT", "RELEASE", "PREPARE", "DEALLOCATE", "LISTEN", "NOTIFY", "UNLISTEN", "LOAD", "RESET",
        "DISCARD", "CHECKPOINT", "CLUSTER", "REFRESH", "SECURITY", "WAITFOR", "SHUTDOWN", "KILL", "BULK",
        "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "OPENXML", "BACKUP", "RESTORE", "DBCC", "USE", "GO",
        "IMPORT", "EXPORT", "OUTFILE", "DUMPFILE", "SHARE", "NOWAIT", "SKIP", "UESCAPE",
        "TABLE", "WHILE", "PRINT", "RAISERROR", "REVERT", "RECONFIGURE", "READTEXT", "WRITETEXT", "UPDATETEXT",
        "RECEIVE", "SETUSER", "GOTO",
    };

    /// <summary>reg* types whose input can resolve or invoke catalog objects; casting to them is refused.</summary>
    private static readonly HashSet<string> RestrictedCastTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "regproc", "regprocedure", "regclass",
    };

    private static readonly HashSet<string> BuiltInDeniedFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        // PostgreSQL
        "pg_sleep", "pg_sleep_for", "pg_sleep_until", "pg_read_file", "pg_read_binary_file", "pg_ls_dir",
        "pg_stat_file", "pg_logdir_ls", "lo_import", "lo_export", "lo_get", "lo_put", "lo_from_bytea", "dblink",
        "dblink_exec", "dblink_connect", "pg_terminate_backend", "pg_cancel_backend", "pg_reload_conf",
        "pg_rotate_logfile", "set_config", "current_setting", "pg_advisory_lock", "pg_advisory_xact_lock",
        "pg_try_advisory_lock", "query_to_xml", "query_to_xml_and_xmlschema", "table_to_xml", "cursor_to_xml",
        "nextval", "setval", "txid_current", "pg_switch_wal", "pg_create_restore_point", "pg_file_write",
        "pg_notify", "pg_ls_waldir", "pg_backend_pid", "regprocin", "regprocedurein", "regclassin",
        // SQL Server
        "xp_cmdshell", "xp_dirtree", "xp_fileexist", "xp_regread", "xp_subdirs", "sp_executesql",
        "sp_oacreate", "sp_oamethod", "sp_configure", "openrowset", "openquery", "opendatasource",
        "fn_get_audit_file", "fn_xe_file_target_read_file", "fn_trace_gettable",
        // SQLite
        "load_extension", "readfile", "writefile", "edit", "fts3_tokenizer", "zipfile", "sqlar_compress",
        "randomblob", "zeroblob",
        // Generic
        "sleep", "benchmark",
    };

    private static readonly HashSet<string> ParenKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "IN", "EXISTS", "AS", "OVER", "FILTER", "WITHIN", "VALUES", "FROM", "JOIN", "ON", "USING", "AND",
        "OR", "NOT", "SELECT", "WHERE", "HAVING", "WHEN", "THEN", "ELSE", "LATERAL", "ANY", "ALL", "SOME",
        "UNION", "EXCEPT", "INTERSECT", "MATERIALIZED", "RECURSIVE", "WITH", "BY", "IS", "LIKE", "BETWEEN",
        "CASE", "DISTINCT", "APPLY", "TOP", "RETURN",
    };

    private static readonly HashSet<string> ClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "JOIN", "INNER", "LEFT", "RIGHT", "FULL",
        "CROSS", "OUTER", "ON", "USING", "UNION", "EXCEPT", "INTERSECT", "WINDOW", "FETCH", "NATURAL", "FOR",
        "OPTION", "QUALIFY", "TABLESAMPLE", "WITH", "APPLY", "AS", "SELECT",
    };

    public static GuardResult Check(string sql, SqlPolicy policy, SchemaCatalog? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return GuardResult.Reject("Query is empty.");
        }

        List<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(sql, policy.Dialect);
        }
        catch (SqlSyntaxException ex)
        {
            return GuardResult.Reject($"Query could not be parsed: {ex.Message}");
        }

        while (tokens.Count > 0 && tokens[^1].IsSymbol(";"))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        if (tokens.Count == 0)
        {
            return GuardResult.Reject("Query is empty.");
        }

        if (tokens.Any(t => t.IsSymbol(";")))
        {
            return GuardResult.Reject("Only a single statement is allowed (stacked queries are rejected).");
        }

        var first = tokens.FindIndex(t => !t.IsSymbol("("));
        if (first < 0 || !(tokens[first].IsWord("SELECT") || tokens[first].IsWord("WITH")))
        {
            return GuardResult.Reject("Only SELECT or WITH ... SELECT statements are allowed.");
        }

        foreach (var t in tokens)
        {
            if (t.Kind == SqlTokenKind.Word && ForbiddenKeywords.Contains(t.Text))
            {
                return GuardResult.Reject($"Keyword '{t.Text.ToUpperInvariant()}' is not allowed in a read-only query.");
            }

            if (t.Kind == SqlTokenKind.Parameter)
            {
                return GuardResult.Reject($"Variables and parameters ('{t.Text}') are not allowed.");
            }
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (IsRestrictedCastTarget(tokens, i))
            {
                return GuardResult.Reject($"Cast to '{tokens[i].Text}' is not allowed in a read-only query.");
            }
        }

        var depth = new int[tokens.Count];
        var functionParen = new bool[tokens.Count];
        if (!ComputeNesting(tokens, depth, functionParen, out var nestingError))
        {
            return GuardResult.Reject(nestingError!);
        }

        var denied = new HashSet<string>(BuiltInDeniedFunctions, StringComparer.OrdinalIgnoreCase);
        denied.UnionWith(policy.DeniedFunctions);
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].IsIdentifier && tokens[i + 1].IsSymbol("(") && denied.Contains(tokens[i].Text))
            {
                return GuardResult.Reject($"Function '{tokens[i].Text}' is denied by policy.");
            }
        }

        var ctes = CollectCtes(tokens, depth);
        var refs = new List<TableRef>();
        var refFrom = new List<int>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var isFrom = t.IsWord("FROM") && !functionParen[i] && !(i > 0 && tokens[i - 1].IsWord("DISTINCT"));
            var isJoin = t.IsWord("JOIN") || t.IsWord("APPLY");
            if (!isFrom && !isJoin)
            {
                continue;
            }

            var before = refs.Count;
            var error = ParseTableList(tokens, i + 1, single: isJoin, refs);
            if (error is null && isJoin)
            {
                error = FindCommaJoinTables(tokens, depth, i, refs);
            }

            if (error is not null)
            {
                return GuardResult.Reject(error);
            }

            refFrom.AddRange(Enumerable.Repeat(i, refs.Count - before));
        }

        var rules = new List<(TableRef Ref, TableRule Rule, string Schema)>();
        for (var n = 0; n < refs.Count; n++)
        {
            var r = refs[n];
            if (r.Schema is null && IsCteReference(ctes, r.Table, refFrom[n], policy.Dialect))
            {
                continue;
            }

            // SQL Server resolves an unqualified name through the login's default schema, which the policy cannot see.
            if (r.Schema is null && policy.Dialect == SqlDialect.SqlServer)
            {
                return GuardResult.Reject("SQL Server requires schema-qualified table names (for example dbo.users).");
            }

            var rule = policy.FindTable(r.Schema, r.Table);
            if (rule is null)
            {
                return GuardResult.Reject($"Table '{r.Display}' is not allowed by policy.");
            }

            rules.Add((r, rule, r.Schema ?? policy.DefaultSchema));
        }

        var columnError = CheckColumns(tokens, depth, ctes, rules, catalog);
        columnError ??= CheckSetOperationWildcards(tokens, rules);
        return columnError is null ? new GuardResult(true, null, refs) : GuardResult.Reject(columnError);
    }

    /// <summary>True when token <paramref name="i"/> is a restricted reg* type used as the target of '::' or CAST(... AS ...).</summary>
    private static bool IsRestrictedCastTarget(List<SqlToken> tokens, int i)
    {
        if (!tokens[i].IsIdentifier || !RestrictedCastTypes.Contains(tokens[i].Text))
        {
            return false;
        }

        var start = i;
        while (start >= 2 && tokens[start - 1].IsSymbol(".") && tokens[start - 2].IsIdentifier)
        {
            start -= 2;
        }

        if (start == 0)
        {
            return false;
        }

        if (tokens[start - 1].IsSymbol("::"))
        {
            return true;
        }

        return tokens[start - 1].IsWord("AS") && IsInsideCast(tokens, start - 1);
    }

    private static bool IsInsideCast(List<SqlToken> tokens, int index)
    {
        var open = 0;
        for (var k = index - 1; k >= 0; k--)
        {
            if (tokens[k].IsSymbol(")"))
            {
                open++;
            }
            else if (tokens[k].IsSymbol("("))
            {
                if (open == 0)
                {
                    return k > 0 && tokens[k - 1].IsWord("CAST");
                }

                open--;
            }
        }

        return false;
    }

    private static bool ComputeNesting(List<SqlToken> tokens, int[] depth, bool[] functionParen, out string? error)
    {
        var stack = new Stack<bool>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.IsSymbol(")"))
            {
                if (stack.Count == 0)
                {
                    error = "Unbalanced parentheses.";
                    return false;
                }

                stack.Pop();
            }

            depth[i] = stack.Count;
            functionParen[i] = stack.Count > 0 && stack.Peek();
            if (t.IsSymbol("("))
            {
                var prev = i > 0 ? tokens[i - 1] : default;
                var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
                var isFunction = i > 0 && prev.IsIdentifier && !(prev.Kind == SqlTokenKind.Word && ParenKeywords.Contains(prev.Text))
                    && !next.IsWord("SELECT") && !next.IsWord("WITH");
                stack.Push(isFunction);
            }
        }

        error = stack.Count == 0 ? null : "Unbalanced parentheses.";
        return error is null;
    }

    /// <summary>Where a CTE is visible: body token range, the WITH token that opens its list, and the first token after that list's scope.</summary>
    private sealed record CteScope(string Name, int Open, int Close, int WithIndex, int ScopeEnd, bool IsRecursive);

    private sealed record CteInfo(List<(int Open, int Close, bool HasColumnList)> Bodies, List<CteScope> Scopes);

    private static CteInfo CollectCtes(List<SqlToken> tokens, int[] depth)
    {
        var info = new CteInfo([], []);
        for (var k = 1; k < tokens.Count; k++)
        {
            var prev = tokens[k - 1];
            if (!tokens[k].IsIdentifier || !(prev.IsWord("WITH") || prev.IsWord("RECURSIVE") || prev.IsSymbol(",")))
            {
                continue;
            }

            var j = k + 1;
            var hasColumnList = false;
            if (j < tokens.Count && tokens[j].IsSymbol("("))
            {
                hasColumnList = true;
                j = MatchParen(tokens, j) + 1;
            }

            if (j >= tokens.Count || !tokens[j].IsWord("AS"))
            {
                continue;
            }

            j++;
            while (j < tokens.Count && (tokens[j].IsWord("NOT") || tokens[j].IsWord("MATERIALIZED")))
            {
                j++;
            }

            if (j < tokens.Count && tokens[j].IsSymbol("("))
            {
                var close = MatchParen(tokens, j);
                info.Bodies.Add((j, close, hasColumnList));
                var with = FindWithStart(tokens, depth, k);
                if (with >= 0)
                {
                    var recursive = with + 1 < tokens.Count && tokens[with + 1].IsWord("RECURSIVE");
                    info.Scopes.Add(new CteScope(tokens[k].Text, j, close, with, FindScopeEnd(tokens, depth, with), recursive));
                }
            }
        }

        return info;
    }

    /// <summary>Index of the nearest WITH at the same nesting depth before CTE name token <paramref name="k"/>, or -1.</summary>
    private static int FindWithStart(List<SqlToken> tokens, int[] depth, int k)
    {
        for (var m = k - 1; m >= 0 && depth[m] >= depth[k]; m--)
        {
            if (depth[m] == depth[k] && tokens[m].IsWord("WITH"))
            {
                return m;
            }
        }

        return -1;
    }

    /// <summary>First index after WITH token <paramref name="with"/> that closes its enclosing parenthesis, or the token count at top level.</summary>
    private static int FindScopeEnd(List<SqlToken> tokens, int[] depth, int with)
    {
        for (var m = with + 1; m < tokens.Count; m++)
        {
            if (depth[m] < depth[with])
            {
                return m;
            }
        }

        return tokens.Count;
    }

    /// <summary>
    /// True when the unqualified reference <paramref name="name"/> at FROM/JOIN token <paramref name="from"/> resolves to a CTE.
    /// A CTE is visible in the rest of its WITH scope; inside its own body only a self-reference is treated as the CTE when the
    /// engine resolves it that way (always for SQL Server and SQLite, only with RECURSIVE on PostgreSQL). Sibling bodies are
    /// visible only to RECURSIVE lists.
    /// </summary>
    private static bool IsCteReference(CteInfo ctes, string name, int from, SqlDialect dialect) =>
        ctes.Scopes.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
            && (from > s.Close && from < s.ScopeEnd
                || from > s.Open && from < s.Close && (s.IsRecursive || dialect != SqlDialect.Postgres)
                || s.IsRecursive && ctes.Scopes.Any(t => t.WithIndex == s.WithIndex && from > t.Open && from < t.Close)));

    private static int MatchParen(List<SqlToken> tokens, int open)
    {
        var d = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            if (tokens[i].IsSymbol("("))
            {
                d++;
            }
            else if (tokens[i].IsSymbol(")") && --d == 0)
            {
                return i;
            }
        }

        return tokens.Count - 1;
    }

    /// <summary>Deepest allowed nesting of parenthesised table lists in FROM/JOIN before the guard gives up.</summary>
    private const int MaxFromNesting = 32;

    private static string? ParseTableList(List<SqlToken> tokens, int j, bool single, List<TableRef> refs) =>
        ParseTableList(tokens, j, single, refs, tokens.Count, nesting: 0);

    private static string? ParseTableList(List<SqlToken> tokens, int j, bool single, List<TableRef> refs, int end, int nesting)
    {
        while (j < end)
        {
            if (tokens[j].IsWord("LATERAL") || tokens[j].IsWord("ONLY"))
            {
                j++;
                continue;
            }

            if (tokens[j].IsSymbol("("))
            {
                var close = MatchParen(tokens, j);
                var inner = j + 1 < tokens.Count ? tokens[j + 1] : default;
                if (!(inner.IsWord("SELECT") || inner.IsWord("WITH") || inner.IsWord("VALUES")))
                {
                    // Parenthesised table or join, e.g. FROM (users, secrets): its tables are real references.
                    if (nesting >= MaxFromNesting)
                    {
                        return "FROM clause is nested too deeply.";
                    }

                    var error = ParseTableList(tokens, j + 1, single: false, refs, close, nesting + 1);
                    if (error is not null)
                    {
                        return error;
                    }
                }

                j = close + 1;
            }
            else if (tokens[j].IsIdentifier)
            {
                var parts = new List<string> { tokens[j].Text };
                j++;
                while (j + 1 < end && tokens[j].IsSymbol(".") && tokens[j + 1].IsIdentifier)
                {
                    parts.Add(tokens[j + 1].Text);
                    j += 2;
                }

                if (j < end && tokens[j].IsSymbol("("))
                {
                    return $"Table-valued function '{string.Join('.', parts)}' is not allowed in FROM.";
                }

                if (parts.Count > 2)
                {
                    return $"Cross-database reference '{string.Join('.', parts)}' is not allowed.";
                }

                refs.Add(parts.Count == 2 ? new TableRef(parts[0], parts[1]) : new TableRef(null, parts[0]));
            }
            else
            {
                return null;
            }

            if (j < end && tokens[j].IsWord("AS"))
            {
                j++;
            }

            if (j < end && tokens[j].IsIdentifier && !(tokens[j].Kind == SqlTokenKind.Word && ClauseKeywords.Contains(tokens[j].Text)))
            {
                j++;
                if (j < end && tokens[j].IsSymbol("("))
                {
                    j = MatchParen(tokens, j) + 1;
                }
            }

            if (single || j >= end || !tokens[j].IsSymbol(","))
            {
                return null;
            }

            j++;
        }

        return null;
    }

    /// <summary>
    /// Finds a comma join that follows the JOIN or APPLY at token <paramref name="join"/>, as in "a JOIN b ON c, secrets",
    /// and adds its tables to <paramref name="refs"/>. The scan stops at the first clause keyword at the join's depth
    /// (ON, USING and AS are part of the join itself); commas inside parentheses are never table lists.
    /// </summary>
    private static string? FindCommaJoinTables(List<SqlToken> tokens, int[] depth, int join, List<TableRef> refs)
    {
        var d = depth[join];
        for (var j = join + 1; j < tokens.Count && depth[j] >= d; j++)
        {
            if (depth[j] > d)
            {
                continue;
            }

            if (tokens[j].IsSymbol(","))
            {
                return ParseTableList(tokens, j + 1, single: false, refs);
            }

            if (tokens[j].Kind == SqlTokenKind.Word && ClauseKeywords.Contains(tokens[j].Text)
                && !tokens[j].IsWord("AS") && !tokens[j].IsWord("ON") && !tokens[j].IsWord("USING"))
            {
                return null;
            }
        }

        return null;
    }

    private static string? CheckColumns(
        List<SqlToken> tokens,
        int[] depth,
        CteInfo ctes,
        List<(TableRef Ref, TableRule Rule, string Schema)> rules,
        SchemaCatalog? catalog)
    {
        if (rules.Count == 0)
        {
            return null;
        }

        // Column name -> the referenced table that denies it. A name denied by any referenced table is denied for the statement.
        var deniedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var masked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, rule, schema) in rules)
        {
            masked.UnionWith(rule.Masked);
            if (catalog is null)
            {
                continue;
            }

            var columns = catalog.ColumnsOf(schema, rule.Name);
            if (columns.Count == 0 && rule.HasColumnAllowlist)
            {
                return $"Columns of '{schema}.{rule.Name}' could not be verified against the database catalog.";
            }

            foreach (var col in columns)
            {
                if (!rule.IsColumnAllowed(col.Column))
                {
                    deniedBy.TryAdd(col.Column, $"{schema}.{rule.Name}");
                }
            }
        }

        var restricted = rules.Any(r => r.Rule.HasColumnAllowlist);
        var maskedReferenced = rules.Any(r => r.Rule.Masked.Count > 0);
        var hasSetOperation = tokens.Any(t => t.IsWord("UNION") || t.IsWord("EXCEPT") || t.IsWord("INTERSECT"));
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var prev = i > 0 ? tokens[i - 1] : default;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
            if (IsWildcard(tokens, i))
            {
                if (restricted)
                {
                    return "SELECT * is not allowed on tables with a column allowlist; list the columns explicitly.";
                }

                if (depth[i] > 0 && maskedReferenced)
                {
                    return "SELECT * is not allowed inside a subquery or CTE over tables with masked columns.";
                }
            }

            if (!t.IsIdentifier || next.IsSymbol("(") || next.IsSymbol("."))
            {
                continue;
            }

            if (deniedBy.TryGetValue(t.Text, out var deniedOn))
            {
                return $"Column '{t.Text}' is not allowed by policy (denied on {deniedOn}).";
            }

            if (!masked.Contains(t.Text) || prev.IsWord("AS") && i >= 2 && string.Equals(tokens[i - 2].Text, t.Text, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (hasSetOperation)
            {
                return $"Masked column '{t.Text}' cannot be used together with UNION, EXCEPT or INTERSECT.";
            }

            var cte = ctes.Bodies.FirstOrDefault(b => i > b.Open && i < b.Close);
            var inCte = cte != default;
            if (inCte && cte.HasColumnList)
            {
                return $"Masked column '{t.Text}' cannot be renamed through a CTE column list.";
            }

            var zoneOk = depth[i] == 0 || inCte && depth[i] == depth[cte.Open] + 1;
            var qualifierStart = prev.IsSymbol(".") && i >= 3 ? tokens[i - 3] : prev;
            var projected = IsProjectionStart(qualifierStart) && (i + 1 == tokens.Count || next.IsWord("FROM") || next.IsSymbol(",")
                || next.IsSymbol(")") && inCte
                || next.IsWord("AS") && i + 2 < tokens.Count && string.Equals(tokens[i + 2].Text, t.Text, StringComparison.OrdinalIgnoreCase));
            if (!zoneOk || !projected || !InSelectList(tokens, depth, i))
            {
                return $"Masked column '{t.Text}' may only be selected directly by its own name, not filtered, sorted, joined or transformed.";
            }
        }

        return null;
    }

    /// <summary>
    /// Rejects a '*' projection when the statement combines SELECTs with UNION, EXCEPT or INTERSECT and a referenced table masks
    /// a column. Result column names come from the first SELECT only, so a wildcard in another branch can carry a masked column
    /// under a different name and escape <see cref="GatewayService"/> masking.
    /// </summary>
    private static string? CheckSetOperationWildcards(List<SqlToken> tokens, List<(TableRef Ref, TableRule Rule, string Schema)> rules)
    {
        if (!rules.Any(r => r.Rule.Masked.Count > 0)
            || !tokens.Any(t => t.IsWord("UNION") || t.IsWord("EXCEPT") || t.IsWord("INTERSECT")))
        {
            return null;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].IsSymbol("*"))
            {
                continue;
            }

            // Skip back over a qualifier chain such as u.* or main.users.* to the token that precedes the projection.
            var start = i;
            while (start >= 2 && tokens[start - 1].IsSymbol(".") && tokens[start - 2].IsIdentifier)
            {
                start -= 2;
            }

            var before = start > 0 ? tokens[start - 1] : default;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
            if (IsProjectionStart(before) && (i + 1 == tokens.Count || next.IsWord("FROM") || next.IsSymbol(",")))
            {
                return "SELECT * cannot be combined with UNION, EXCEPT or INTERSECT over tables with masked columns; list the columns explicitly.";
            }
        }

        return null;
    }

    private static bool InSelectList(List<SqlToken> tokens, int[] depth, int index)
    {
        for (var k = index - 1; k >= 0 && depth[k] >= depth[index]; k--)
        {
            if (depth[k] != depth[index] || tokens[k].Kind != SqlTokenKind.Word)
            {
                continue;
            }

            if (tokens[k].IsWord("SELECT"))
            {
                return true;
            }

            if (tokens[k].IsWord("FROM") || tokens[k].IsWord("WHERE") || tokens[k].IsWord("BY") || tokens[k].IsWord("ON")
                || tokens[k].IsWord("HAVING") || tokens[k].IsWord("JOIN"))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// True when token <paramref name="i"/> is a '*' projection (bare, or qualified such as u.* or TOP (n) *). Multiplication always
    /// has a right operand and count(*) is a function argument, so neither matches.
    /// </summary>
    private static bool IsWildcard(List<SqlToken> tokens, int i)
    {
        if (!tokens[i].IsSymbol("*"))
        {
            return false;
        }

        if (i >= 2 && tokens[i - 1].IsSymbol("(") && tokens[i - 2].IsIdentifier)
        {
            return false;
        }

        var next = i + 1 < tokens.Count ? tokens[i + 1] : default;
        return i + 1 == tokens.Count || next.IsWord("FROM") || next.IsSymbol(",") || next.IsSymbol(")");
    }

    private static bool IsProjectionStart(SqlToken prev) =>
        prev.IsWord("SELECT") || prev.IsSymbol(",") || prev.IsWord("DISTINCT") || prev.IsWord("ALL") || prev.Kind == SqlTokenKind.Number;
}
