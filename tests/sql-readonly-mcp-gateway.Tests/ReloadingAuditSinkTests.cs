using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class ReloadingAuditSinkTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Reload_switching_audit_kind_from_jsonl_to_sqlite_routes_new_entries()
    {
        var sqlitePath = Path.Combine(_db.Directory, "audit.db");
        _db.WritePolicy($"audit:\n  kind: jsonl\n  path: \"{_db.AuditPath}\"");
        using var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var audit = new ReloadingAuditSink(policies);
        using var service = new GatewayService(policies, audit);

        await service.RunQueryAsync("SELECT id FROM orders WHERE id = 1");
        Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));

        _db.WritePolicy($"audit:\n  kind: sqlite\n  path: \"{sqlitePath}\"");
        Assert.True(policies.Reload());

        await service.RunQueryAsync("SELECT id FROM orders WHERE id = 2");
        Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));

        SqliteConnection.ClearAllPools();
        await using var conn = new SqliteConnection($"Data Source={sqlitePath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        using var count = conn.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM audit WHERE outcome = 'ok'";
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Unwritable_audit_path_does_not_break_run_query()
    {
        // The audit path is an existing directory, so every append fails.
        _db.WritePolicy($"audit:\n  kind: jsonl\n  path: \"{_db.Directory}\"");
        using var policies = new PolicyProvider(_db.PolicyPath, watch: false);
        using var audit = new ReloadingAuditSink(policies);
        using var service = new GatewayService(policies, audit);

        var text = await service.RunQueryAsync("SELECT id FROM orders WHERE id <= 2 ORDER BY id");
        Assert.Contains("| 1 |", text);
        Assert.Contains("| 2 |", text);
        Assert.DoesNotContain("Error:", text);

        var schema = await service.DescribeSchemaAsync();
        Assert.Contains("Audit unavailable", schema);
    }
}
