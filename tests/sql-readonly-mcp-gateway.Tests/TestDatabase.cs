using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

/// <summary>Creates a throwaway SQLite database plus a policy file in a temp directory.</summary>
public sealed class TestDatabase : IDisposable
{
    public TestDatabase(string? extraPolicy = null, int rows = 30)
    {
        Directory = Path.Combine(Path.GetTempPath(), "sqlgw-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        DbPath = Path.Combine(Directory, "app.db");
        ConnectionString = $"Data Source={DbPath};Pooling=False";
        using (var conn = new SqliteConnection(ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, email TEXT, password_hash TEXT);
                CREATE TABLE orders (id INTEGER PRIMARY KEY, user_id INTEGER, total REAL, created_at TEXT);
                CREATE TABLE secrets (k TEXT, v TEXT);
                INSERT INTO secrets VALUES ('api', 'top-secret');
                """;
            cmd.ExecuteNonQuery();
            for (var i = 1; i <= rows; i++)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO users VALUES ($i, $n, $e, 'hash'); INSERT INTO orders VALUES ($i, $i, $t, '2026-01-01');";
                ins.Parameters.AddWithValue("$i", i);
                ins.Parameters.AddWithValue("$n", "user" + i);
                ins.Parameters.AddWithValue("$e", $"user{i}@example.com");
                ins.Parameters.AddWithValue("$t", i * 1.5);
                ins.ExecuteNonQuery();
            }
        }

        PolicyPath = Path.Combine(Directory, "policy.yaml");
        WritePolicy(extraPolicy ?? "");
        AuditPath = Path.Combine(Directory, "audit.jsonl");
    }

    public string Directory { get; }

    public string DbPath { get; }

    public string ConnectionString { get; }

    public string PolicyPath { get; }

    public string AuditPath { get; }

    public void WritePolicy(string extra, string users = "columns: [id, name, email]\n        masked: [email]") =>
        File.WriteAllText(PolicyPath, $"""
            dialect: sqlite
            connectionString: "{ConnectionString}"
            maxRows: 10
            timeoutSeconds: 5
            {extra}
            schemas:
              - name: main
                tables:
                  - name: users
                    {users}
                  - name: orders
            """);

    public (PolicyProvider Policies, GatewayService Service, JsonlAuditSink Audit) CreateService()
    {
        var policies = new PolicyProvider(PolicyPath, watch: false);
        var audit = new JsonlAuditSink(AuditPath);
        return (policies, new GatewayService(policies, audit), audit);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
