using System.Text.Json;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class ExplainQueryTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Huge_plan_is_truncated_to_token_budget()
    {
        _db.WritePolicy("tokenBudget: 500");
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        var stub = new StubAdapter { ExplainOverride = (_, _, _) => Task.FromResult(new QueryPlan(12.5, new string('x', 50000))) };
        using (policies)
        using (audit)
        using (var service = new GatewayService(policies, audit, _ => stub))
        {
            var text = await service.ExplainQueryAsync("SELECT id FROM orders");
            Assert.True(text.Length <= 2000);
            Assert.StartsWith("Estimated cost: 12.5", text);
            Assert.Contains("plan truncated to", text);
            Assert.Contains("of 50000 characters", text);
        }
    }

    [Fact]
    public async Task Small_plan_is_not_annotated()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.ExplainQueryAsync("SELECT id FROM orders WHERE id = 3");
            Assert.Contains("SEARCH", text);
            Assert.DoesNotContain("truncated", text);
        }
    }

    [Fact]
    public async Task Backticks_in_plan_do_not_close_the_fence()
    {
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        var stub = new StubAdapter { ExplainOverride = (_, _, _) => Task.FromResult(new QueryPlan(1, "SCAN orders WHERE note = '```'")) };
        using (policies)
        using (audit)
        using (var service = new GatewayService(policies, audit, _ => stub))
        {
            var text = await service.ExplainQueryAsync("SELECT id FROM orders");
            Assert.Equal(2, text.Split('\n').Count(l => l.StartsWith("```", StringComparison.Ordinal)));
            Assert.Contains("'''", text);
        }
    }

    [Fact]
    public async Task Plan_parse_failure_is_reported_and_audited()
    {
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        var stub = new StubAdapter { ExplainOverride = (_, _, _) => throw new JsonException("bad plan") };
        using (policies)
        using (audit)
        using (var service = new GatewayService(policies, audit, _ => stub))
        {
            Assert.Equal("Error: bad plan", await service.ExplainQueryAsync("SELECT id FROM orders"));
        }

        var line = Assert.Single(File.ReadAllLines(_db.AuditPath));
        Assert.Contains("\"outcome\":\"error\"", line);
        Assert.Contains("\"tool\":\"explain_query\"", line);
    }

    [Fact]
    public async Task Missing_connection_string_is_reported()
    {
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        var stub = new StubAdapter { ExplainOverride = (_, _, _) => throw new InvalidOperationException("Policy does not define a connection string.") };
        using (policies)
        using (audit)
        using (var service = new GatewayService(policies, audit, _ => stub))
        {
            var text = await service.ExplainQueryAsync("SELECT id FROM orders");
            Assert.StartsWith("Error:", text);
        }
    }

    [Fact]
    public async Task Rejected_explain_is_audited()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.ExplainQueryAsync("SELECT k FROM secrets");
            Assert.StartsWith("Rejected:", text);
        }

        Assert.Contains("\"outcome\":\"rejected\"", Assert.Single(File.ReadAllLines(_db.AuditPath)));
    }

    [Fact]
    public async Task Cancelled_explain_is_audited_and_rethrown()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.ExplainQueryAsync("SELECT id FROM orders", new CancellationToken(canceled: true)));
        }

        var line = Assert.Single(File.ReadAllLines(_db.AuditPath));
        Assert.Contains("\"outcome\":\"cancelled\"", line);
        Assert.Contains("\"tool\":\"explain_query\"", line);
    }

    /// <summary>Delegates every call to SQLite, except <see cref="ExplainOverride"/> when set.</summary>
    private sealed class StubAdapter : IDialectAdapter
    {
        private readonly SqliteDialectAdapter _inner = new();

        public Func<ReadOnlySession, string, CancellationToken, Task<QueryPlan>>? ExplainOverride { get; init; }

        public SqlDialect Dialect => _inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            _inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            _inner.LoadCatalogAsync(session, cancellationToken);

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            ExplainOverride is null ? _inner.ExplainAsync(session, sql, cancellationToken) : ExplainOverride(session, sql, cancellationToken);

        public string QuoteIdentifier(string identifier) => _inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            _inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => _inner.WrapWithLimit(sql, maxRows);
    }
}
