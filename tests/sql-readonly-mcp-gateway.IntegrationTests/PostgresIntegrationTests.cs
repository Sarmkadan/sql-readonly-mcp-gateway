using System.Data.Common;
using System.Diagnostics;
using Npgsql;

namespace SqlReadonlyMcpGateway.IntegrationTests;

/// <summary>
/// Runs the PostgreSQL adapter and the gateway against a real server. Set SQLGW_PG to a connection string for a
/// disposable database: each test creates its own schema and drops it again, so the role needs CREATE on the database.
/// </summary>
public sealed class PostgresIntegrationTests
{
    private const string Variable = "SQLGW_PG";

    // Far more work than any test timeout; statement_timeout (or the gateway's own timer) must cancel it.
    private const string LongRunningSelect =
        "SELECT count(*) FROM generate_series(1, 100000000) a CROSS JOIN generate_series(1, 100000000) b";

    private static string ConnectionString => Environment.GetEnvironmentVariable(Variable)!;

    [RequiresDatabaseFact(Variable)]
    public async Task WriteThroughSession_FailsInReadOnlyTransaction()
    {
        await using var schema = await TempSchema.CreateAsync(ConnectionString, "CREATE TABLE events (id int);");
        var adapter = new PostgresDialectAdapter(schema.Name);

        foreach (var write in new[] { "CREATE TABLE written_by_session (id int)", "INSERT INTO events VALUES (1)" })
        {
            // A failed statement aborts the transaction, so each write gets its own session.
            await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 5, CancellationToken.None);
            using var cmd = session.CreateCommand(write);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal("25006", ex.SqlState); // read_only_sql_transaction
        }
    }

    [RequiresDatabaseFact(Variable)]
    public async Task StatementTimeout_CancelsLongSelectRunThroughSession()
    {
        await using var schema = await TempSchema.CreateAsync(ConnectionString, string.Empty);
        var adapter = new PostgresDialectAdapter(schema.Name);
        await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 1, CancellationToken.None);
        using var cmd = session.CreateCommand(LongRunningSelect);
        // Disable the client-side CommandTimeout so only the server's statement_timeout can stop the statement.
        cmd.CommandTimeout = 0;

        var started = Stopwatch.GetTimestamp();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.True(elapsed < TimeSpan.FromSeconds(60), $"Cancellation took {elapsed}.");
        Assert.Equal("57014", ex.SqlState); // query_canceled
    }

    [RequiresDatabaseFact(Variable)]
    public async Task GatewayService_MapsStatementTimeoutToTimeoutMessage()
    {
        await using var schema = await TempSchema.CreateAsync(
            ConnectionString,
            "CREATE TABLE \"MixedCase Table\" (id int); INSERT INTO \"MixedCase Table\" SELECT g FROM generate_series(1, 100000) g;");
        var directory = Path.Combine(Path.GetTempPath(), "sqlgw-it-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var policyPath = Path.Combine(directory, "policy.yaml");
            File.WriteAllText(policyPath, $"""
                dialect: postgres
                connectionStringEnv: {Variable}
                defaultSchemaName: "{schema.Name}"
                maxRows: 10
                timeoutSeconds: 1
                schemas:
                  - name: "{schema.Name}"
                    tables:
                      - name: "MixedCase Table"
                """);
            using var policies = new PolicyProvider(policyPath, watch: false);
            using var service = new GatewayService(policies, new NullAuditSink());

            var result = await service.RunQueryAsync(
                "SELECT count(*) FROM \"MixedCase Table\" a CROSS JOIN \"MixedCase Table\" b");

            Assert.StartsWith("Error: Query exceeded the timeout of 1s", result, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [RequiresDatabaseFact(Variable)]
    public async Task LoadCatalog_IncludesColumnCommentsForMixedCaseNames()
    {
        await using var schema = await TempSchema.CreateAsync(ConnectionString, """
            CREATE TABLE "MixedCase Table" ("Order Id" int, "a.b""c" text, plain int);
            COMMENT ON COLUMN "MixedCase Table"."Order Id" IS 'the order key';
            COMMENT ON COLUMN "MixedCase Table"."a.b""c" IS 'quoted name';
            """);
        var adapter = new PostgresDialectAdapter(schema.Name);
        await using var session = await adapter.OpenReadOnlyAsync(ConnectionString, 5, CancellationToken.None);

        var catalog = await adapter.LoadCatalogAsync(session, CancellationToken.None);

        var columns = catalog.Where(c => c.Schema == schema.Name && c.Table == "MixedCase Table")
            .ToDictionary(c => c.Column, StringComparer.Ordinal);
        Assert.Equal(3, columns.Count);
        Assert.Equal("the order key", columns["Order Id"].Comment);
        Assert.Equal("quoted name", columns["a.b\"c"].Comment);
        Assert.Null(columns["plain"].Comment);
    }

    /// <summary>A uniquely named, mixed-case schema that is dropped on disposal.</summary>
    private sealed class TempSchema : IAsyncDisposable
    {
        private readonly string _connectionString;

        private TempSchema(string connectionString, string name)
        {
            _connectionString = connectionString;
            Name = name;
        }

        public string Name { get; }

        /// <summary>Creates the schema and runs <paramref name="setupSql"/> in one transaction, so a failed setup leaves nothing behind.</summary>
        public static async Task<TempSchema> CreateAsync(string connectionString, string setupSql)
        {
            var name = "Sqlgw_It_" + Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using (var cmd = new NpgsqlCommand(
                $"CREATE SCHEMA {Quote(name)}; SET LOCAL search_path TO {Quote(name)}; {setupSql}", connection, tx))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return new TempSchema(connectionString, name);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {Quote(Name)} CASCADE", connection);
            await cmd.ExecuteNonQueryAsync();
        }

        private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
