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
    public void Plan_parsers_read_engine_costs()
    {
        Assert.Equal(1234.5, PostgresDialectAdapter.ParseTotalCost("""[{"Plan":{"Node Type":"Seq Scan","Total Cost":1234.5}}]"""));
        Assert.Equal(7.25, SqlServerDialectAdapter.ParseSubtreeCost("""<ShowPlanXML><Stmt StatementSubTreeCost="0.5"/><Stmt StatementSubTreeCost="7.25"/></ShowPlanXML>"""));
        Assert.Equal(100, SqliteDialectAdapter.EstimateStepCost("SCAN orders"));
        Assert.Equal(5, SqliteDialectAdapter.EstimateStepCost("SEARCH orders USING INTEGER PRIMARY KEY (rowid=?)"));
    }

    [Fact]
    public void Sample_queries_quote_identifiers_per_dialect()
    {
        Assert.Equal("SELECT TOP 5 [a]]b] FROM [dbo].[t]", new SqlServerDialectAdapter().BuildSampleQuery("dbo", "t", ["a]b"], 5));
        Assert.Equal("SELECT \"a\"\"b\" FROM \"public\".\"t\" LIMIT 5", new PostgresDialectAdapter().BuildSampleQuery("public", "t", ["a\"b"], 5));
    }
}
