using System.Data.Common;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class ConnectionErrorSanitizingTests : IDisposable
{
    private const string DriverMessage = "password authentication failed for user \"reporting_ro\" at db.internal:5432";

    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Connection_failure_text_never_reaches_any_tool_response_or_audit()
    {
        var diagnostics = new List<string>();
        using var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var audit = new JsonlAuditSink(_db.AuditPath);
        using var service = new GatewayService(policies, audit, _ => new ThrowingAdapter(new FakeDbException(DriverMessage)))
        {
            Diagnostics = diagnostics.Add,
        };

        var responses = new[]
        {
            await service.RunQueryAsync("SELECT id FROM orders"),
            await service.DescribeSchemaAsync(),
            await service.FindColumnsAsync("id"),
            await service.SampleRowsAsync("orders"),
            await service.ExplainQueryAsync("SELECT id FROM orders"),
        };

        foreach (var text in responses)
        {
            Assert.Contains("Database connection failed", text);
            Assert.DoesNotContain("reporting_ro", text);
            Assert.DoesNotContain("db.internal", text);
        }

        var auditText = await File.ReadAllTextAsync(_db.AuditPath);
        Assert.DoesNotContain("reporting_ro", auditText);
        Assert.DoesNotContain("db.internal", auditText);
        Assert.Contains(diagnostics, message => message.Contains("reporting_ro", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Argument_exception_from_connection_string_is_generic()
    {
        var diagnostics = new List<string>();
        using var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var audit = new JsonlAuditSink(_db.AuditPath);
        using var service = new GatewayService(policies, audit, _ => new ThrowingAdapter(new ArgumentException("Keyword not supported: 'hostt'")))
        {
            Diagnostics = diagnostics.Add,
        };

        var text = await service.RunQueryAsync("SELECT id FROM orders");

        Assert.Contains("Database connection failed", text);
        Assert.DoesNotContain("hostt", text);
        Assert.Contains(diagnostics, message => message.Contains("hostt", StringComparison.Ordinal));
    }

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class ThrowingAdapter(Exception error) : IDialectAdapter
    {
        public SqlDialect Dialect => SqlDialect.Sqlite;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            Task.FromException<ReadOnlySession>(error);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public string QuoteIdentifier(string identifier) => throw new NotSupportedException();

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            throw new NotSupportedException();

        public string? WrapWithLimit(string sql, int maxRows) => null;
    }
}
