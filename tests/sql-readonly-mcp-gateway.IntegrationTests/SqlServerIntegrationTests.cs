using System.Globalization;
using Microsoft.Data.SqlClient;

namespace SqlReadonlyMcpGateway.IntegrationTests;

/// <summary>
/// Runs the SQL Server adapter against a real server. Set SQLGW_MSSQL to a connection string for a disposable
/// database: each test creates its own schema and drops it again, so the login needs ALTER on the database.
/// </summary>
public sealed class SqlServerIntegrationTests
{
    private const string Variable = "SQLGW_MSSQL";

    private static string ConnectionString => Environment.GetEnvironmentVariable(Variable)!;

    [RequiresDatabaseFact(Variable)]
    public async Task ShowplanXml_LeavesSessionUsable()
    {
        await using var schema = await TempSchema.CreateAsync(ConnectionString);
        await ExecuteAsync(ConnectionString, $"CREATE TABLE [{schema.Name}].[Orders] ([Order Id] int NOT NULL)");
        var adapter = new SqlServerDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 5, CancellationToken.None);

        var plan = await adapter.ExplainAsync(session, $"SELECT [Order Id] FROM [{schema.Name}].[Orders]", CancellationToken.None);
        Assert.Contains("StatementSubTreeCost", plan.Text, StringComparison.Ordinal);

        // SHOWPLAN_XML is back off: the statement runs and returns its row instead of a plan.
        Assert.Equal(42, await ScalarIntAsync(session, "SELECT 42"));

        await adapter.ExplainAsync(session, $"SELECT [Order Id] FROM [{schema.Name}].[Orders]", CancellationToken.None);
        Assert.Equal(43, await ScalarIntAsync(session, "SELECT 43"));
    }

    [RequiresDatabaseFact(Variable)]
    public async Task ShowplanXml_IsSwitchedOffWhenExplainedStatementFails()
    {
        var adapter = new SqlServerDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 5, CancellationToken.None);

        await Assert.ThrowsAnyAsync<SqlException>(() =>
            adapter.ExplainAsync(session, "SELECT * FROM sqlgw_it_no_such_table", CancellationToken.None));

        Assert.Equal(42, await ScalarIntAsync(session, "SELECT 42"));
    }

    [RequiresDatabaseFact(Variable)]
    public async Task LoadCatalog_IncludesMsDescriptionForColumns()
    {
        await using var schema = await TempSchema.CreateAsync(ConnectionString);
        await ExecuteAsync(ConnectionString, $"CREATE TABLE [{schema.Name}].[Orders] ([Order Id] int NOT NULL, [plain] int NULL)");
        await ExecuteAsync(ConnectionString, $"""
            EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'the order key',
                @level0type = N'SCHEMA', @level0name = N'{schema.Name}',
                @level1type = N'TABLE', @level1name = N'Orders',
                @level2type = N'COLUMN', @level2name = N'Order Id';
            """);

        var adapter = new SqlServerDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 5, CancellationToken.None);
        var catalog = await adapter.LoadCatalogAsync(session, CancellationToken.None);

        var columns = catalog.Where(c => c.Schema == schema.Name && c.Table == "Orders")
            .ToDictionary(c => c.Column, StringComparer.Ordinal);
        Assert.Equal(2, columns.Count);
        Assert.Equal("int", columns["Order Id"].DataType);
        Assert.Equal("the order key", columns["Order Id"].Comment);
        Assert.Null(columns["plain"].Comment);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarIntAsync(ReadOnlySession session, string sql)
    {
        using var cmd = session.CreateCommand(sql);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>A uniquely named schema that is emptied and dropped on disposal.</summary>
    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly string _connectionString;

        private TempSchema(string connectionString, string name)
        {
            _connectionString = connectionString;
            Name = name;
        }

        public string Name { get; }

        public static async Task<TempSchema> CreateAsync(string connectionString)
        {
            var schema = new TempSchema(connectionString, "sqlgw_it_" + Guid.NewGuid().ToString("N"));
            await ExecuteAsync(connectionString, $"CREATE SCHEMA [{schema.Name}]");
            return schema;
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var cmd = new SqlCommand("""
                DECLARE @drop nvarchar(max) = N'';
                SELECT @drop += N'DROP TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema;
                EXEC sys.sp_executesql @drop;
                DECLARE @dropSchema nvarchar(300) = N'DROP SCHEMA ' + QUOTENAME(@schema);
                EXEC sys.sp_executesql @dropSchema;
                """, connection);
            cmd.Parameters.AddWithValue("@schema", Name);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
