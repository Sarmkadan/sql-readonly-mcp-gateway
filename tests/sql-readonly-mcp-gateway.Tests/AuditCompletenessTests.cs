namespace SqlReadonlyMcpGateway.Tests;

public sealed class AuditCompletenessTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Cancelled_call_is_audited_and_rethrown()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.RunQueryAsync("SELECT id FROM orders", ResultFormat.Markdown, new CancellationToken(canceled: true)));
        }

        var lines = File.ReadAllLines(_db.AuditPath);
        var line = Assert.Single(lines);
        Assert.Contains("\"outcome\":\"cancelled\"", line);
        Assert.Contains("\"tool\":\"run_query\"", line);
    }

    [Fact]
    public async Task Unexpected_exception_is_audited_and_reported()
    {
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        using (policies)
        using (audit)
        using (var service = new GatewayService(policies, audit, _ => new ThrowingAdapter()))
        {
            var text = await service.RunQueryAsync("SELECT id FROM orders");
            Assert.Equal("Error: the query failed unexpectedly (InvalidCastException).", text);
            Assert.DoesNotContain("secret-detail", text);
        }

        var line = Assert.Single(File.ReadAllLines(_db.AuditPath));
        Assert.Contains("\"outcome\":\"error\"", line);
        Assert.Contains("InvalidCastException: boom secret-detail", line);
    }

    [Fact]
    public async Task Timeout_is_still_reported_as_error()
    {
        _db.WritePolicy("");
        File.WriteAllText(_db.PolicyPath, File.ReadAllText(_db.PolicyPath).Replace("timeoutSeconds: 5", "timeoutSeconds: 1", StringComparison.Ordinal));
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT max(x) FROM c");
        }

        var line = Assert.Single(File.ReadAllLines(_db.AuditPath));
        Assert.Contains("\"outcome\":\"error\"", line);
        Assert.Contains("timeout", line, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Delegates to the SQLite adapter, except that opening a read-only session always fails.</summary>
    private sealed class ThrowingAdapter : IDialectAdapter
    {
        private readonly SqliteDialectAdapter _inner = new();

        public SqlDialect Dialect => _inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            throw new InvalidCastException("boom secret-detail");

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            _inner.LoadCatalogAsync(session, cancellationToken);

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            _inner.ExplainAsync(session, sql, cancellationToken);

        public string QuoteIdentifier(string identifier) => _inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            _inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => _inner.WrapWithLimit(sql, maxRows);
    }
}
