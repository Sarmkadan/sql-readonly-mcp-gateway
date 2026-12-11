using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class CatalogCacheTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task New_column_is_enforced_after_ttl()
    {
        _db.WritePolicy("catalogTtlSeconds: 300", users: "columns: [id, name]");
        var clock = new FakeClock();
        var (policies, service, audit) = Create(clock, new LoadCounter());
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("SELECT id FROM users");

            using (var writer = new SqliteConnection(_db.ConnectionString))
            {
                writer.Open();
                using var cmd = writer.CreateCommand();
                cmd.CommandText = "ALTER TABLE users ADD COLUMN ssn TEXT";
                cmd.ExecuteNonQuery();
            }

            // Inside the TTL window the catalog is still the old one, so the new column is not yet known.
            var before = await service.RunQueryAsync("SELECT ssn FROM users");
            Assert.DoesNotContain("Rejected:", before);

            clock.Advance(TimeSpan.FromSeconds(301));

            var after = await service.RunQueryAsync("SELECT ssn FROM users");
            Assert.StartsWith("Rejected:", after);
            Assert.Contains("ssn", after);
        }
    }

    [Fact]
    public async Task Ttl_zero_never_expires()
    {
        _db.WritePolicy("catalogTtlSeconds: 0");
        var clock = new FakeClock();
        var loads = new LoadCounter();
        var (policies, service, audit) = Create(clock, loads);
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("SELECT id FROM users");
            clock.Advance(TimeSpan.FromHours(10));
            await service.RunQueryAsync("SELECT id FROM users");

            Assert.Equal(1, loads.Count);
        }
    }

    [Fact]
    public async Task Concurrent_first_calls_load_catalog_once()
    {
        var loads = new LoadCounter();
        var (policies, service, audit) = Create(new FakeClock(), loads);
        using (policies)
        using (service)
        using (audit)
        {
            var calls = Enumerable.Range(0, 20).Select(_ => service.RunQueryAsync("SELECT id FROM orders WHERE id <= 2"));
            await Task.WhenAll(calls);

            Assert.Equal(1, loads.Count);
        }
    }

    [Fact]
    public async Task Reload_invalidates_cache()
    {
        var loads = new LoadCounter();
        var (policies, service, audit) = Create(new FakeClock(), loads);
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("SELECT id FROM orders WHERE id <= 2");
            Assert.True(policies.Reload());
            await service.RunQueryAsync("SELECT id FROM orders WHERE id <= 2");

            Assert.Equal(2, loads.Count);
        }
    }

    private (PolicyProvider Policies, GatewayService Service, JsonlAuditSink Audit) Create(FakeClock clock, LoadCounter loads)
    {
        var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        var audit = new JsonlAuditSink(_db.AuditPath);
        var service = new GatewayService(policies, audit, _ => new CountingAdapter(new SqliteDialectAdapter(), loads)) { Clock = clock };
        return (policies, service, audit);
    }

    private sealed class LoadCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class CountingAdapter(IDialectAdapter inner, LoadCounter loads) : IDialectAdapter
    {
        public SqlDialect Dialect => inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken)
        {
            loads.Increment();
            return inner.LoadCatalogAsync(session, cancellationToken);
        }

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            inner.ExplainAsync(session, sql, cancellationToken);

        public string QuoteIdentifier(string identifier) => inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => inner.WrapWithLimit(sql, maxRows);
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
