using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class SupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlgw-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static AuditEntry Entry(int i) => new(DateTimeOffset.UnixEpoch, "run_query", $"SELECT {i}", "ok", null, i, 3);

    [Fact]
    public async Task Jsonl_sink_writes_one_line_per_entry_under_concurrency()
    {
        using var sink = new JsonlAuditSink(Path.Combine(_dir, "a.jsonl"));
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => sink.WriteAsync(Entry(i))));
        var lines = await File.ReadAllLinesAsync(Path.Combine(_dir, "a.jsonl"));
        Assert.Equal(50, lines.Length);
        Assert.All(lines, l => System.Text.Json.JsonDocument.Parse(l).Dispose());
    }

    [Fact]
    public async Task Sqlite_sink_persists_entries()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "audit.db");
        using (var sink = new SqliteAuditSink(path))
        {
            await sink.WriteAsync(Entry(1));
            await sink.WriteAsync(Entry(2) with { Outcome = "rejected", Reason = "nope" });
        }

        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*), sum(outcome = 'rejected') FROM audit";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
    }

    [Fact]
    public void Fuzzy_matcher_ranks_exact_then_partial_and_uses_comments()
    {
        var columns = new[]
        {
            new ColumnInfo("main", "users", "email", "TEXT", null),
            new ColumnInfo("main", "users", "email_verified_at", "TEXT", null),
            new ColumnInfo("main", "orders", "total", "REAL", "Gross amount in euro"),
            new ColumnInfo("main", "orders", "id", "INTEGER", null),
        };
        var matches = FuzzyMatcher.Find(columns, "email");
        Assert.Equal(["email", "email_verified_at"], matches.Select(m => m.Column.Column));
        Assert.Equal("total", FuzzyMatcher.Find(columns, "amount").Single().Column.Column);
        Assert.Equal("email", FuzzyMatcher.Find(columns, "emial").First().Column.Column);
        Assert.Empty(FuzzyMatcher.Find(columns, "  "));
    }

    [Fact]
    public void Fuzzy_matcher_handles_huge_query_quickly()
    {
        var columns = Enumerable.Range(0, 5000)
            .Select(i => new ColumnInfo("main", "t", $"col_{i:0000}", "TEXT", $"synthetic description of column {i:0000}".PadRight(60, '.')))
            .ToList();
        var query = new string('x', 1_000_000);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var matches = FuzzyMatcher.Find(columns, query);
        stopwatch.Stop();

        Assert.Empty(matches);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public void Fuzzy_matcher_ignores_tokens_beyond_cap()
    {
        var columns = new[]
        {
            new ColumnInfo("main", "users", "email", "TEXT", null),
            new ColumnInfo("main", "users", "email_verified_at", "TEXT", null),
            new ColumnInfo("main", "orders", "total", "REAL", "Gross amount in euro"),
            new ColumnInfo("main", "orders", "id", "INTEGER", null),
        };
        // Digit-only filler tokens share no letters with any column token, so they cannot prefix- or fuzzy-match.
        var random = new Random(42);
        var filler = Enumerable.Range(0, 500).Select(_ => random.Next(10_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture));
        var words = filler.ToList();
        var query = "email " + string.Join(' ', words);
        // "email" plus six 8-digit words is 59 characters; a seventh word would exceed the 64-character cap.
        var capped = "email " + string.Join(' ', words.Take(6));

        var withExtras = FuzzyMatcher.Find(columns, query, minScore: 0.0);
        var withoutExtras = FuzzyMatcher.Find(columns, capped, minScore: 0.0);
        Assert.Equal(withoutExtras.Select(m => (m.Column.Column, m.Score)), withExtras.Select(m => (m.Column.Column, m.Score)));
        Assert.Equal("email", FuzzyMatcher.Find(columns, "email", minScore: 0.0).First().Column.Column);
    }

    [Theory]
    [InlineData("email", "emial")]
    [InlineData("created", "create")]
    [InlineData("total", "totals")]
    public void Similarity_early_exit_matches_exact_value_when_close(string a, string b)
    {
        var expected = 1.0 - (double)FuzzyMatcher.Levenshtein(a, b) / Math.Max(a.Length, b.Length);
        Assert.Equal(expected, FuzzyMatcher.Similarity(a, b));
    }

    [Fact]
    public void Similarity_of_very_different_lengths_is_below_half()
    {
        var longText = new string('a', 100);
        Assert.True(FuzzyMatcher.Similarity("a", longText) < 0.5);
    }

    [Fact]
    public void Plan_parsers_read_engine_costs()
    {
        Assert.Equal(1234.5, PostgresDialectAdapter.ParseTotalCost("""[{"Plan":{"Node Type":"Seq Scan","Total Cost":1234.5}}]"""));
        Assert.Equal(7.25, SqlServerDialectAdapter.ParseSubtreeCost("""<ShowPlanXML><Stmt StatementSubTreeCost="0.5"/><Stmt StatementSubTreeCost="7.25"/></ShowPlanXML>"""));
        Assert.Equal(100, SqliteDialectAdapter.EstimateStepCost("SCAN orders"));
        Assert.Equal(5, SqliteDialectAdapter.EstimateStepCost("SEARCH orders USING INTEGER PRIMARY KEY (rowid=?)"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""[{"Plan":{}}]""")]
    public void Postgres_plan_cost_without_total_cost_fails_closed(string json)
    {
        Assert.Throws<InvalidOperationException>(() => PostgresDialectAdapter.ParseTotalCost(json));
    }

    [Fact]
    public void Postgres_plan_cost_is_read_invariantly_under_de_DE()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.Equal(12.5, PostgresDialectAdapter.ParseTotalCost("""[{"Plan":{"Total Cost":12.5}}]"""));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("<ShowPlanXML/>")]
    public void SqlServer_plan_cost_without_subtree_cost_fails_closed(string xml)
    {
        Assert.Throws<InvalidOperationException>(() => SqlServerDialectAdapter.ParseSubtreeCost(xml));
    }

    [Fact]
    public void SqlServer_plan_cost_takes_largest_statement_subtree_cost()
    {
        Assert.Equal(7.25, SqlServerDialectAdapter.ParseSubtreeCost("""<ShowPlanXML><Stmt StatementSubTreeCost="0.5"/><Stmt StatementSubTreeCost="7.25"/></ShowPlanXML>"""));
    }

    [Fact]
    public void Postgres_session_sets_timeout_and_default_schema_search_path()
    {
        var sql = PostgresDialectAdapter.BuildSessionSql(15, "app");
        Assert.Contains("search_path = \"app\"", sql);
        Assert.Contains("statement_timeout = 15000", sql);
    }

    [Fact]
    public void Postgres_session_bounds_locks_idle_transactions_and_pins_string_syntax()
    {
        var sql = PostgresDialectAdapter.BuildSessionSql(15);
        Assert.Contains("statement_timeout = 15000", sql);
        Assert.Contains("lock_timeout = 15000", sql);
        Assert.Contains("standard_conforming_strings = on", sql);
        Assert.Contains("idle_in_transaction_session_timeout = 20000", sql);
    }

    [Fact]
    public void Postgres_session_timeouts_do_not_overflow_for_large_values()
    {
        var sql = PostgresDialectAdapter.BuildSessionSql(int.MaxValue);
        Assert.Contains("statement_timeout = 2147483647", sql);
    }

    [Fact]
    public void SqlServer_session_sets_lock_timeout_and_session_options()
    {
        var sql = SqlServerDialectAdapter.BuildSessionSql(7);
        Assert.Contains("LOCK_TIMEOUT 7000", sql);
        Assert.Contains("NOCOUNT ON", sql);
        Assert.Contains("XACT_ABORT ON", sql);
    }

    [Fact]
    public void Postgres_connection_gets_gateway_application_name_unless_set()
    {
        Assert.Contains("Application Name=sql-readonly-mcp-gateway", PostgresDialectAdapter.WithApplicationName("Host=x"));
        Assert.Contains("Application Name=mine", PostgresDialectAdapter.WithApplicationName("Host=x;Application Name=mine"));
    }

    [Fact]
    public void Sample_queries_quote_identifiers_per_dialect()
    {
        Assert.Equal("SELECT TOP 5 [a]]b] FROM [dbo].[t]", new SqlServerDialectAdapter().BuildSampleQuery("dbo", "t", ["a]b"], 5));
        Assert.Equal("SELECT \"a\"\"b\" FROM \"public\".\"t\" LIMIT 5", new PostgresDialectAdapter().BuildSampleQuery("public", "t", ["a\"b"], 5));
    }
}
