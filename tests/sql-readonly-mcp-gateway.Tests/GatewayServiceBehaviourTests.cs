using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class GatewayServiceBehaviourTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task QueryAsync_throws_for_rejected_statement()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var ex = await Assert.ThrowsAsync<QueryRejectedException>(() => service.QueryAsync("SELECT k FROM secrets"));
            Assert.Contains("secrets", ex.Message);
        }
    }

    [Fact]
    public async Task QueryAsync_returns_typed_rows_with_masking()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, email FROM users WHERE id = 1");
            Assert.Equal(new[] { "id", "email" }, result.Columns);
            Assert.Equal(1L, result.Rows[0][0]);
            Assert.Equal("***", result.Rows[0][1]);
        }
    }

    [Fact]
    public async Task Masked_null_stays_null()
    {
        using (var conn = new SqliteConnection(_db.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO users (id, name, email, password_hash) VALUES (31, 'nobody', NULL, 'hash')";
            cmd.ExecuteNonQuery();
        }

        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, email FROM users WHERE id = 31");
            Assert.Null(result.Rows[0][1]);
        }
    }

    [Fact]
    public async Task Custom_mask_value_is_used()
    {
        _db.WritePolicy("maskValue: \"[hidden]\"");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, email FROM users WHERE id = 1");
            Assert.Equal("[hidden]", result.Rows[0][1]);
        }
    }

    [Fact]
    public async Task Exactly_max_rows_does_not_flag_limit()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id FROM orders WHERE id <= 10");
            Assert.Equal(10, result.Rows.Count);
            Assert.False(result.RowLimitHit);
            Assert.DoesNotContain("maxRows=", await service.RunQueryAsync("SELECT id FROM orders WHERE id <= 10"));
        }
    }

    [Fact]
    public async Task One_more_than_max_rows_flags_limit()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id FROM orders WHERE id <= 11");
            Assert.Equal(10, result.Rows.Count);
            Assert.True(result.RowLimitHit);
        }
    }

    [Fact]
    public async Task Duplicate_column_names_are_both_returned()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT u.id, o.id FROM users u JOIN orders o ON o.user_id = u.id WHERE u.id = 2");
            Assert.Equal(new[] { "id", "id" }, result.Columns);
            Assert.Equal(2L, result.Rows[0][0]);
            Assert.Equal(2L, result.Rows[0][1]);
        }
    }

    [Fact]
    public async Task Csv_format_masks_and_has_header()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id, email FROM users WHERE id = 1", ResultFormat.Csv);
            Assert.Equal("id,email\n1,***\n", text);
        }
    }

    [Fact]
    public async Task Describe_schema_filters_by_table_substring()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.DescribeSchemaAsync("ORD");
            Assert.Contains("## main.orders", text);
            Assert.DoesNotContain("## main.users", text);
        }
    }

    [Fact]
    public async Task Describe_schema_reports_no_match()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.Equal("No permitted tables match.", await service.DescribeSchemaAsync("zzz"));
        }
    }

    [Fact]
    public async Task Describe_schema_ends_with_limits_without_cost_ceiling()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var lines = (await service.DescribeSchemaAsync()).TrimEnd('\n').Split('\n');
            var last = lines[^1];
            Assert.StartsWith("Limits: maxRows=10, timeout=5s", last);
            Assert.DoesNotContain("maxCost", last);
        }
    }

    [Fact]
    public async Task Describe_schema_limits_include_cost_ceiling_when_set()
    {
        _db.WritePolicy("maxCost: 50");
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var lines = (await service.DescribeSchemaAsync()).TrimEnd('\n').Split('\n');
            Assert.Contains("maxCost=50", lines[^1]);
        }
    }

    [Fact]
    public async Task Find_columns_clamps_limit_to_at_least_one()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            // Header and separator lines come first; every line after them is one match.
            var zero = (await service.FindColumnsAsync("id", 0)).TrimEnd('\n').Split('\n');
            Assert.Equal(3, zero.Length);
            var negative = (await service.FindColumnsAsync("id", -5)).TrimEnd('\n').Split('\n');
            Assert.Equal(3, negative.Length);
        }
    }

    [Fact]
    public async Task Database_error_is_audited_with_reason()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await service.RunQueryAsync("SELECT missing_column FROM orders");
            var line = Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));
            Assert.Contains("\"outcome\":\"error\"", line);
            Assert.Contains("missing_column", line);
        }
    }

    [Fact]
    public async Task Rejected_explain_is_audited()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await service.ExplainQueryAsync("SELECT k FROM secrets");
            var line = Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));
            Assert.Contains("\"tool\":\"explain_query\"", line);
            Assert.Contains("\"outcome\":\"rejected\"", line);
        }
    }

    [Fact]
    public async Task Sample_rows_is_audited_under_its_own_tool_name()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            await service.SampleRowsAsync("orders", 3);
            var line = Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));
            Assert.Contains("\"tool\":\"sample_rows\"", line);
            Assert.Contains("\"outcome\":\"ok\"", line);
            Assert.Contains("\"rowCount\":3", line);
        }
    }

    // The by-name defence in ResolveColumns (a denied column dropped from the result even when it reaches the result
    // some other way) has no test here: the guard refuses every statement that could produce it with this fixture.
    // SELECT * over the restricted users table is refused, and an alias such as "AS password_hash" is refused because
    // the denied name appears in the statement text. Only a wildcard over an unrestricted table that also has a column
    // with the denied name would reach it, and the fixture has no such table.
}
