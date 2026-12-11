using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class SqliteCatalogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sqlgw-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly string _connectionString;

    public SqliteCatalogTests()
    {
        Directory.CreateDirectory(_directory);
        var dbPath = Path.Combine(_directory, "catalog.db");
        _connectionString = $"Data Source={dbPath};Pooling=False";
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE people (id INTEGER PRIMARY KEY, email TEXT, email_lower TEXT GENERATED ALWAYS AS (lower(email)) VIRTUAL);
            INSERT INTO people (id, email) VALUES (1, 'A@Example.com');
            CREATE VIEW v AS SELECT id AS pid FROM people;
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Catalog_includes_generated_columns()
    {
        var adapter = new SqliteDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(_connectionString, 5, default);
        var catalog = await adapter.LoadCatalogAsync(session, default);

        var columns = catalog.Where(c => c.Table == "people").Select(c => c.Column).ToList();
        Assert.Equal(new[] { "id", "email", "email_lower" }, columns);
    }

    [Fact]
    public async Task Generated_column_outside_allowlist_is_rejected()
    {
        var policyPath = Path.Combine(_directory, "policy.yaml");
        File.WriteAllText(policyPath, $"""
            dialect: sqlite
            connectionString: "{_connectionString}"
            maxRows: 10
            timeoutSeconds: 5
            audit:
              kind: none
            schemas:
              - name: main
                tables:
                  - name: people
                    columns: [id]
            """);

        using var policies = new PolicyProvider(policyPath, watch: false);
        using var service = new GatewayService(policies, new NullAuditSink());

        var text = await service.RunQueryAsync("SELECT email_lower FROM people");
        Assert.StartsWith("Rejected:", text);
        Assert.Contains("email_lower", text);
        Assert.DoesNotContain("example.com", text);
    }

    [Fact]
    public async Task Catalog_lists_view_columns()
    {
        var adapter = new SqliteDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(_connectionString, 5, default);
        var catalog = await adapter.LoadCatalogAsync(session, default);

        Assert.Contains(catalog, c => c.Table == "v" && c.Column == "pid");
    }
}
