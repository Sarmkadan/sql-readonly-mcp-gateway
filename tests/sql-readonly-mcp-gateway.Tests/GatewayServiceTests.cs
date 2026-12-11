namespace SqlReadonlyMcpGateway.Tests;

public sealed class GatewayServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Run_query_returns_markdown_with_masked_values()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id, email FROM users WHERE id <= 2 ORDER BY id");
            Assert.Contains("| id | email |", text);
            Assert.Contains("| 1 | *** |", text);
            Assert.DoesNotContain("example.com", text);
        }
    }

    [Fact]
    public async Task Relative_data_source_resolves_against_policy_directory()
    {
        var policy = File.ReadAllText(_db.PolicyPath).Replace(_db.ConnectionString, "Data Source=app.db;Pooling=False");
        File.WriteAllText(_db.PolicyPath, policy);
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id FROM orders WHERE id = 1");
            Assert.Contains("| 1 |", text);
        }
    }

    [Fact]
    public async Task Row_limit_caps_results_and_adds_note()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id FROM orders");
            Assert.Equal(10, result.Rows.Count);
            Assert.True(result.RowLimitHit);
            var text = await service.RunQueryAsync("SELECT id FROM orders", ResultFormat.Csv);
            Assert.Contains("maxRows=10", text);
        }
    }

    [Fact]
    public async Task Rejected_query_is_audited_and_never_executed()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT k, v FROM secrets");
            Assert.StartsWith("Rejected:", text);
            var lines = await File.ReadAllLinesAsync(_db.AuditPath);
            Assert.Contains("\"outcome\":\"rejected\"", Assert.Single(lines));
        }
    }

    [Fact]
    public async Task Parenthesised_table_cannot_reach_unlisted_table()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT k, v FROM (secrets)");
            Assert.StartsWith("Rejected:", text);
            Assert.DoesNotContain("top-secret", text);
        }
    }

    [Fact]
    public async Task Successful_query_is_audited_with_row_count()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("SELECT id FROM orders WHERE id <= 3");
            var line = Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));
            Assert.Contains("\"outcome\":\"ok\"", line);
            Assert.Contains("\"rowCount\":3", line);
        }
    }

    [Fact]
    public async Task Session_is_read_only_even_if_guard_were_bypassed()
    {
        var adapter = new SqliteDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(_db.ConnectionString, 5, default);
        using var cmd = session.CreateCommand("DELETE FROM users");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Long_running_query_is_interrupted_by_timeout()
    {
        _db.WritePolicy("");
        File.WriteAllText(_db.PolicyPath, File.ReadAllText(_db.PolicyPath).Replace("timeoutSeconds: 5", "timeoutSeconds: 1", StringComparison.Ordinal));
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var started = DateTime.UtcNow;
            var text = await service.RunQueryAsync("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT max(x) FROM c");
            Assert.Contains("timeout", text, StringComparison.OrdinalIgnoreCase);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Cost_ceiling_rejects_expensive_plans()
    {
        _db.WritePolicy("maxCost: 50");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.StartsWith("Rejected: Estimated cost", await service.RunQueryAsync("SELECT id FROM orders"));
            Assert.DoesNotContain("Rejected", await service.RunQueryAsync("SELECT id FROM orders WHERE id = 3"));
        }
    }

    [Fact]
    public async Task Explain_reports_cost_and_plan()
    {
        _db.WritePolicy("maxCost: 50");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.ExplainQueryAsync("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id");
            Assert.Contains("Estimated cost", text);
            Assert.Contains("SCAN", text);
            Assert.Contains("exceeds maxCost", text);
        }
    }

    [Fact]
    public async Task Sample_rows_uses_only_permitted_columns()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.SampleRowsAsync("users", 3);
            Assert.Contains("| id | name | email |", text);
            Assert.DoesNotContain("password_hash", text);
            Assert.DoesNotContain("hash", text);
            Assert.Equal(3, text.Split('\n').Count(l => l.StartsWith("| ", StringComparison.Ordinal)) - 1);
            Assert.StartsWith("Rejected:", await service.SampleRowsAsync("secrets"));
        }
    }

    [Fact]
    public async Task Describe_schema_hides_unlisted_tables_and_columns()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.DescribeSchemaAsync();
            Assert.Contains("## main.users", text);
            Assert.Contains("## main.orders", text);
            Assert.DoesNotContain("secrets", text);
            Assert.DoesNotContain("password_hash", text);
            Assert.Contains("| email | TEXT | yes |", text);
        }
    }

    [Fact]
    public async Task Find_columns_matches_fuzzily_within_policy()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.FindColumnsAsync("createdAt");
            Assert.Contains("created_at", text);
            Assert.Contains("No permitted columns", await service.FindColumnsAsync("password"));
        }
    }

    [Fact]
    public async Task Policy_reload_changes_enforcement_and_refreshes_catalog()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.StartsWith("Rejected:", await service.RunQueryAsync("SELECT password_hash FROM users"));
            _db.WritePolicy("", users: "masked: [email]");
            Assert.True(policies.Reload());
            var text = await service.RunQueryAsync("SELECT password_hash FROM users WHERE id = 1");
            Assert.Contains("hash", text);
        }
    }

    [Fact]
    public async Task Wildcard_set_operation_over_masked_table_is_rejected_and_audited()
    {
        _db.WritePolicy("", users: "masked: [email]");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT * FROM orders UNION ALL SELECT * FROM users");
            Assert.StartsWith("Rejected:", text);
            var lines = await File.ReadAllLinesAsync(_db.AuditPath);
            Assert.Contains("\"outcome\":\"rejected\"", Assert.Single(lines));
        }
    }

    [Fact]
    public async Task Plain_wildcard_over_masked_table_still_masks_column()
    {
        _db.WritePolicy("", users: "masked: [email]");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT * FROM users WHERE id = 1");
            Assert.Contains("user1 | *** |", text);
            Assert.DoesNotContain("example.com", text);
        }
    }

    [Fact]
    public async Task Explicit_set_operation_and_wildcard_over_unmasked_tables_are_allowed()
    {
        _db.WritePolicy("", users: "masked: [email]");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.DoesNotContain("Rejected", await service.RunQueryAsync("SELECT id, name FROM users UNION SELECT id, user_id FROM orders"));
            Assert.DoesNotContain("Rejected", await service.RunQueryAsync("SELECT * FROM orders UNION SELECT * FROM orders"));
        }
    }

    [Fact]
    public async Task Database_errors_are_reported_not_thrown()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT missing_column FROM orders");
            Assert.StartsWith("Error:", text);
        }
    }
}
