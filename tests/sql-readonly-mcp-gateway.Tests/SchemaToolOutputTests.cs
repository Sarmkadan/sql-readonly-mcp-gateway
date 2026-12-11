using System.Text;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class SchemaToolOutputTests : IDisposable
{
    private const string HostileComment = "a | b\n## injected\n| x | y |";

    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Comment_with_pipes_and_newlines_stays_in_one_cell()
    {
        var catalog = new[]
        {
            new ColumnInfo("main", "users", "id", "INTEGER", null),
            new ColumnInfo("main", "users", "status", "TEXT", HostileComment),
        };
        using var policies = WritePolicy(["users"], tokenBudget: 4000);
        using var service = CreateService(policies, catalog);

        var text = await service.DescribeSchemaAsync();

        var rows = text.Split('\n').Where(l => l.StartsWith("| status |", StringComparison.Ordinal)).ToList();
        Assert.Single(rows);
        Assert.Contains("a \\| b ## injected", text);
        Assert.DoesNotContain(text.Split('\n'), l => l.StartsWith("## injected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Describe_schema_respects_token_budget()
    {
        var catalog = SyntheticTables(300, columns: 10);
        using var policies = WritePolicy(catalog.Select(c => c.Table).Distinct(), tokenBudget: 1000);
        using var service = CreateService(policies, catalog);

        var text = await service.DescribeSchemaAsync();

        Assert.True(text.Length <= 4000, $"Output is {text.Length} characters.");
        Assert.Contains("## main.t000", text);
        Assert.Contains("more tables omitted", text);
        var lastLine = text.TrimEnd().Split('\n')[^1];
        Assert.StartsWith("Limits:", lastLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Table_filter_bypasses_truncation()
    {
        var catalog = SyntheticTables(300, columns: 10);
        using var policies = WritePolicy(catalog.Select(c => c.Table).Distinct(), tokenBudget: 1000);
        using var service = CreateService(policies, catalog);

        var text = await service.DescribeSchemaAsync("t299");

        Assert.Contains("## main.t299", text);
        Assert.DoesNotContain("omitted", text);
    }

    [Fact]
    public async Task Find_columns_escapes_comments()
    {
        var catalog = new[]
        {
            new ColumnInfo("main", "users", "id", "INTEGER", null),
            new ColumnInfo("main", "users", "status", "TEXT", HostileComment),
        };
        using var policies = WritePolicy(["users"], tokenBudget: 4000);
        using var service = CreateService(policies, catalog);

        var text = await service.FindColumnsAsync("status");

        var rows = text.Split('\n').Where(l => l.StartsWith("| main.users | status |", StringComparison.Ordinal)).ToList();
        Assert.Single(rows);
        Assert.Contains("a \\| b ## injected", text);
        Assert.DoesNotContain(text.Split('\n'), l => l.StartsWith("## injected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Find_columns_truncates_echoed_query()
    {
        var catalog = new[] { new ColumnInfo("main", "users", "id", "INTEGER", null) };
        using var policies = WritePolicy(["users"], tokenBudget: 4000);
        using var service = CreateService(policies, catalog);

        var text = await service.FindColumnsAsync(new string('q', 5000));

        Assert.StartsWith("No permitted columns match", text, StringComparison.Ordinal);
        Assert.True(text.Length < 200, $"Output is {text.Length} characters.");
    }

    private PolicyProvider WritePolicy(IEnumerable<string> tables, int tokenBudget)
    {
        var yaml = new StringBuilder()
            .Append("dialect: sqlite\n")
            .Append("connectionString: \"").Append(_db.ConnectionString).Append("\"\n")
            .Append("maxRows: 10\n")
            .Append("timeoutSeconds: 5\n")
            .Append("tokenBudget: ").Append(tokenBudget).Append('\n')
            .Append("schemas:\n  - name: main\n    tables:\n");
        foreach (var table in tables)
        {
            yaml.Append("      - name: ").Append(table).Append('\n');
        }

        File.WriteAllText(_db.PolicyPath, yaml.ToString());
        return new PolicyProvider(_db.PolicyPath, watch: false);
    }

    private static GatewayService CreateService(PolicyProvider policies, IReadOnlyList<ColumnInfo> catalog) =>
        new(policies, new NullAuditSink(), _ => new SyntheticCatalogAdapter(catalog));

    private static List<ColumnInfo> SyntheticTables(int tables, int columns)
    {
        var result = new List<ColumnInfo>();
        for (var t = 0; t < tables; t++)
        {
            for (var c = 0; c < columns; c++)
            {
                result.Add(new ColumnInfo("main", $"t{t:000}", $"c{c:00}", "TEXT", null));
            }
        }

        return result;
    }

    /// <summary>Uses real SQLite sessions but reports a synthetic catalog, so comments and table counts are fully controlled.</summary>
    private sealed class SyntheticCatalogAdapter(IReadOnlyList<ColumnInfo> catalog) : IDialectAdapter
    {
        private readonly SqliteDialectAdapter _inner = new();

        public SqlDialect Dialect => _inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            _inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            Task.FromResult(catalog);

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            _inner.ExplainAsync(session, sql, cancellationToken);

        public string QuoteIdentifier(string identifier) => _inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            _inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => _inner.WrapWithLimit(sql, maxRows);
    }
}
