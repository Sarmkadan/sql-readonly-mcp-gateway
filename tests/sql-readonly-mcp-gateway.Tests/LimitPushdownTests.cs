using System.Data.Common;
using System.Globalization;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class LimitPushdownTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Sqlite_and_postgres_wrap_with_one_row_of_headroom()
    {
        Assert.Equal("SELECT * FROM (\nSELECT id FROM orders ORDER BY id\n) AS _q LIMIT 11",
            new SqliteDialectAdapter().WrapWithLimit("SELECT id FROM orders ORDER BY id;", 10));
        Assert.Equal("SELECT * FROM (\nSELECT id FROM orders -- trailing note\n) AS _q LIMIT 11",
            new PostgresDialectAdapter().WrapWithLimit("SELECT id FROM orders -- trailing note", 10));
    }

    [Fact]
    public void Sql_server_wraps_with_top_and_appends_offset_when_ordered()
    {
        var adapter = new SqlServerDialectAdapter();
        Assert.Equal("SELECT TOP (11) * FROM (\nSELECT id, total FROM orders\n) AS _q",
            adapter.WrapWithLimit("SELECT id, total FROM orders", 10));
        Assert.Equal("SELECT TOP (11) * FROM (\nSELECT id FROM orders ORDER BY id\nOFFSET 0 ROWS\n) AS _q",
            adapter.WrapWithLimit("SELECT id FROM orders ORDER BY id", 10));
        Assert.Equal("SELECT TOP (11) * FROM (\nSELECT TOP 5 id FROM orders ORDER BY id OFFSET 0 ROWS\n) AS _q",
            adapter.WrapWithLimit("SELECT TOP 5 id FROM orders ORDER BY id OFFSET 0 ROWS", 10));
    }

    [Theory]
    [InlineData("WITH c AS (SELECT id FROM orders) SELECT id FROM c")]
    [InlineData("SELECT COUNT(*) FROM orders")]
    [InlineData("SELECT id, id FROM orders")]
    [InlineData("SELECT o.id, u.id FROM orders o JOIN users u ON u.id = o.user_id")]
    [InlineData("SELECT * FROM orders")]
    [InlineData("SELECT o.* FROM orders o")]
    [InlineData("SELECT id FROM orders UNION SELECT id FROM orders")]
    [InlineData("SELECT id FROM orders ORDER BY id FOR XML PATH")]
    public void Sql_server_declines_statements_a_derived_table_cannot_hold(string sql) =>
        Assert.Null(new SqlServerDialectAdapter().WrapWithLimit(sql, 10));

    [Fact]
    public void Sql_server_accepts_aliased_expressions()
    {
        Assert.NotNull(new SqlServerDialectAdapter().WrapWithLimit("SELECT COUNT(*) AS n, MAX(total) AS top_total FROM orders", 10));
    }

    [Theory]
    [InlineData(SqlDialect.Sqlite, "SELECT id, total FROM orders WHERE total > 1 ORDER BY total DESC")]
    [InlineData(SqlDialect.Postgres, "SELECT id, total FROM orders WHERE total > 1 ORDER BY total DESC")]
    [InlineData(SqlDialect.SqlServer, "SELECT id, total FROM dbo.orders WHERE total > 1 ORDER BY total DESC")]
    public void Wrapped_statement_still_passes_statement_guard(SqlDialect dialect, string sql)
    {
        var policy = StatementGuardTests.Policy(dialect);
        var catalog = StatementGuardTests.Catalog(dialect == SqlDialect.SqlServer ? "dbo" : dialect == SqlDialect.Postgres ? "public" : "main");
        var adapter = ReadOnlySession.AdapterFor(dialect);

        Assert.True(StatementGuard.Check(sql, policy, catalog).Allowed);
        var wrapped = adapter.WrapWithLimit(sql, 10);
        Assert.NotNull(wrapped);
        Assert.True(StatementGuard.Check(wrapped!, policy, catalog).Allowed, StatementGuard.Check(wrapped!, policy, catalog).Reason);
    }

    [Fact]
    public async Task Small_table_results_are_identical_with_and_without_pushdown()
    {
        using var small = new TestDatabase(rows: 3);
        var (policies, service, audit) = small.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, total FROM orders ORDER BY id");

            Assert.False(result.RowLimitHit);
            Assert.Equal(new[] { "id", "total" }, result.Columns);
            Assert.Equal(new[] { "1|1.5", "2|3", "3|4.5" }, result.Rows.Select(r => $"{Format(r[0])}|{Format(r[1])}"));
        }
    }

    [Fact]
    public async Task Row_limit_on_wrapped_query_returns_exactly_max_rows_and_flags_hit()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id FROM orders ORDER BY id");

            Assert.True(result.RowLimitHit);
            Assert.Equal(Enumerable.Range(1, 10).Select(i => i.ToString(CultureInfo.InvariantCulture)), result.Rows.Select(r => Format(r[0])));
        }
    }

    [Fact]
    public async Task Cost_check_and_execution_both_use_the_wrapped_statement()
    {
        _db.WritePolicy("maxCost: 1000000");
        var recorder = new RecordingAdapter(new SqliteDialectAdapter());
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var service = new GatewayService(policies, new JsonlAuditSink(_db.AuditPath), _ => recorder);
        using (policies)
        {
            var result = await service.QueryAsync("SELECT id FROM orders ORDER BY id");

            Assert.True(result.RowLimitHit);
            Assert.StartsWith("SELECT * FROM (", Assert.Single(recorder.Explained));
            Assert.EndsWith("LIMIT 11", Assert.Single(recorder.Explained));
        }
    }

    [Fact]
    public async Task Masked_table_is_not_pushed_down_and_stays_masked_at_the_limit()
    {
        _db.WritePolicy("maxCost: 1000000");
        var recorder = new RecordingAdapter(new SqliteDialectAdapter());
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var service = new GatewayService(policies, new JsonlAuditSink(_db.AuditPath), _ => recorder);
        using (policies)
        {
            var result = await service.QueryAsync("SELECT id, email FROM users ORDER BY id");

            Assert.True(result.RowLimitHit);
            Assert.Equal(10, result.Rows.Count);
            Assert.All(result.Rows, r => Assert.Equal("***", r[1]));
            Assert.DoesNotContain("SELECT * FROM (", Assert.Single(recorder.Explained));
        }
    }

    private static string Format(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// <summary>Delegates to a real adapter and records the text handed to EXPLAIN, which is the statement that will run.</summary>
    private sealed class RecordingAdapter(IDialectAdapter inner) : IDialectAdapter
    {
        public List<string> Explained { get; } = [];

        public SqlDialect Dialect => inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            inner.LoadCatalogAsync(session, cancellationToken);

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken)
        {
            Explained.Add(sql);
            return inner.ExplainAsync(session, sql, cancellationToken);
        }

        public string QuoteIdentifier(string identifier) => inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => inner.WrapWithLimit(sql, maxRows);
    }
}
