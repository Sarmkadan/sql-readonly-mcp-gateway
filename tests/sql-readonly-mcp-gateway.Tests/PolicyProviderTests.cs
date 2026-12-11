using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class PolicyProviderTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly List<string> _policyDirs = [];

    public void Dispose()
    {
        _db.Dispose();
        foreach (var dir in _policyDirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // Each policy gets its own folder so that relative paths can be checked without touching the process working directory.
    private string WritePolicyFile(string yaml)
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sqlgw-policy-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        _policyDirs.Add(dir);
        var file = Path.Combine(dir, "policy.yaml");
        File.WriteAllText(file, yaml);
        return file;
    }

    public static TheoryData<string> UntouchedSqliteSources => new()
    {
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "absolute.db")),
        ":memory:",
        "file:app.db?mode=ro",
    };

    [Fact]
    public void Relative_audit_path_resolves_against_policy_directory()
    {
        var file = WritePolicyFile("audit: { kind: jsonl, path: logs/audit.jsonl }");
        var policy = PolicyProvider.LoadFile(file);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(file)!, "logs", "audit.jsonl"), policy.Audit.Path);
    }

    [Fact]
    public void Relative_sqlite_data_source_resolves_against_policy_directory()
    {
        var file = WritePolicyFile("connectionString: 'Data Source=app.db;Pooling=False'");
        var policy = PolicyProvider.LoadFile(file);
        var builder = new SqliteConnectionStringBuilder(policy.ConnectionString);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(file)!, "app.db"), builder.DataSource);
        Assert.Contains("Pooling=False", policy.ConnectionString);
    }

    [Theory]
    [MemberData(nameof(UntouchedSqliteSources))]
    public void Absolute_memory_and_uri_sources_are_untouched(string source)
    {
        var file = WritePolicyFile($"connectionString: 'Data Source={source}'");
        var policy = PolicyProvider.LoadFile(file);
        Assert.Equal(source, new SqliteConnectionStringBuilder(policy.ConnectionString).DataSource);
    }

    [Fact]
    public void Non_sqlite_connection_string_is_untouched()
    {
        var file = WritePolicyFile("dialect: postgres\nconnectionString: 'Host=db;Database=shop'");
        Assert.Equal("Host=db;Database=shop", PolicyProvider.LoadFile(file).ConnectionString);
    }

    [Fact]
    public void Audit_none_keeps_path()
    {
        var file = WritePolicyFile("audit: { kind: none, path: logs/audit.jsonl }");
        Assert.Equal("logs/audit.jsonl", PolicyProvider.LoadFile(file).Audit.Path);
    }

    [Fact]
    public void Parse_does_not_rewrite_paths()
    {
        var file = WritePolicyFile("audit: { kind: jsonl, path: logs/audit.jsonl }\nconnectionString: 'Data Source=app.db'");
        var policy = PolicyProvider.Parse(File.ReadAllText(file));
        Assert.Equal("logs/audit.jsonl", policy.Audit.Path);
        Assert.Equal("Data Source=app.db", policy.ConnectionString);
    }

    [Fact]
    public void Parses_yaml_into_policy()
    {
        var policy = PolicyProvider.LoadFile(_db.PolicyPath);
        Assert.Equal(SqlDialect.Sqlite, policy.Dialect);
        Assert.Equal(10, policy.MaxRows);
        var users = policy.FindTable(null, "USERS");
        Assert.NotNull(users);
        Assert.True(users.IsMasked("Email"));
        Assert.False(users.IsColumnAllowed("password_hash"));
        Assert.True(policy.FindTable("main", "orders")!.IsColumnAllowed("anything"));
        Assert.Null(policy.FindTable("other", "users"));
    }

    [Theory]
    [InlineData("maxRows: 0")]
    [InlineData("timeoutSeconds: -1")]
    [InlineData("maxCost: -5")]
    [InlineData("tokenBudget: 10")]
    [InlineData("maxCost: .nan")]
    [InlineData("maxCost: .inf")]
    [InlineData("maxRows: 100001")]
    [InlineData("timeoutSeconds: 3601")]
    [InlineData("tokenBudget: 1000001")]
    public void Invalid_limits_are_rejected(string yaml) =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse(yaml));

    [Fact]
    public void Default_schema_name_overrides_dialect_default()
    {
        var policy = PolicyProvider.Parse("""
            dialect: postgres
            defaultSchemaName: sales
            schemas:
              - name: sales
            """);
        Assert.Equal("sales", policy.DefaultSchema);
    }

    [Fact]
    public void Default_schema_name_must_be_a_listed_schema() =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("""
            dialect: postgres
            defaultSchemaName: nope
            schemas:
              - name: sales
            """));

    [Fact]
    public void Masked_column_outside_allowlist_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("""
            schemas:
              - name: main
                tables:
                  - name: users
                    columns: [id]
                    masked: [email]
            """));

    [Fact]
    public void Empty_collections_are_treated_as_empty()
    {
        var policy = PolicyProvider.Parse("schemas:\n  - name: main\n    tables:");
        Assert.Null(policy.FindTable(null, "users"));

        Assert.Empty(PolicyProvider.Parse("schemas:").Schemas);
    }

    [Fact]
    public void Duplicate_table_is_rejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("""
            schemas:
              - name: main
                tables:
                  - name: users
                  - name: USERS
            """));
        Assert.Contains("users", ex.Message);
    }

    [Fact]
    public void Duplicate_schema_is_rejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("""
            schemas:
              - name: main
              - name: MAIN
            """));
        Assert.Contains("main", ex.Message);
    }

    [Fact]
    public void Null_mask_value_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("maskValue: ~"));

    [Fact]
    public void Blank_audit_path_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PolicyProvider.Parse("audit: { kind: jsonl, path: \"\" }"));
        Assert.Equal(AuditKind.None, PolicyProvider.Parse("audit: { kind: none, path: \"\" }").Audit.Kind);
    }

    [Fact]
    public void Blank_denied_function_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse("deniedFunctions: [\"\"]"));

    [Fact]
    public void Connection_string_from_environment_takes_precedence()
    {
        var name = "SQLGW_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "Data Source=env.db");
        try
        {
            var policy = PolicyProvider.Parse($"connectionString: \"Data Source=file.db\"\nconnectionStringEnv: {name}");
            Assert.Equal("Data Source=env.db", policy.ResolveConnectionString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void Broken_edit_keeps_previous_policy()
    {
        using var provider = new PolicyProvider(_db.PolicyPath, watch: false);
        File.WriteAllText(_db.PolicyPath, "maxRows: [not, a, number");
        Assert.False(provider.Reload());
        Assert.NotNull(provider.LastError);
        Assert.Equal(10, provider.Current.MaxRows);
        Assert.Equal(0, provider.Version);
    }

    [Fact]
    public async Task File_change_is_hot_reloaded()
    {
        using var provider = new PolicyProvider(_db.PolicyPath, watch: true);
        var reloaded = new TaskCompletionSource<SqlPolicy>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Reloaded += (_, p) => reloaded.TrySetResult(p);
        _db.WritePolicy("tokenBudget: 777");
        var winner = await Task.WhenAny(reloaded.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reloaded.Task, winner);
        Assert.Equal(777, provider.Current.TokenBudget);
    }

    [Fact]
    public void Throwing_subscriber_does_not_break_reload()
    {
        using var provider = new PolicyProvider(_db.PolicyPath, watch: false);
        var recorded = false;
        provider.Reloaded += (_, _) => throw new InvalidOperationException("subscriber failure");
        provider.Reloaded += (_, _) => recorded = true;
        _db.WritePolicy("tokenBudget: 777");
        Assert.True(provider.Reload());
        Assert.Equal(777, provider.Current.TokenBudget);
        Assert.True(recorded);
        Assert.Equal(1, provider.Version);
    }

    [Fact]
    public void Reload_failure_raises_event_with_message()
    {
        using var provider = new PolicyProvider(_db.PolicyPath, watch: false);
        var messages = new List<string>();
        provider.ReloadFailed += (_, message) => messages.Add(message);
        File.WriteAllText(_db.PolicyPath, "maxRows: [not, a, number");
        Assert.False(provider.Reload());
        Assert.Single(messages);
        Assert.False(string.IsNullOrWhiteSpace(messages[0]));
        Assert.Equal(provider.LastError, messages[0]);
    }

    [Fact]
    public void Unreadable_path_does_not_throw()
    {
        using var provider = new PolicyProvider(_db.PolicyPath, watch: false);
        File.Delete(_db.PolicyPath);
        Directory.CreateDirectory(_db.PolicyPath);
        Assert.False(provider.Reload());
        Assert.NotNull(provider.LastError);
        Assert.Equal(10, provider.Current.MaxRows);
    }

    [Fact]
    public void Reload_after_dispose_is_ignored()
    {
        var provider = new PolicyProvider(_db.PolicyPath, watch: false);
        var raised = false;
        provider.Reloaded += (_, _) => raised = true;
        provider.Dispose();
        _db.WritePolicy("tokenBudget: 777");
        Assert.False(provider.Reload());
        Assert.False(raised);
    }

    [Fact]
    public async Task Pending_debounce_does_not_fire_after_dispose()
    {
        var provider = new PolicyProvider(_db.PolicyPath, watch: true);
        var raised = false;
        provider.Reloaded += (_, _) => raised = true;
        _db.WritePolicy("tokenBudget: 777");
        provider.Dispose();
        await Task.Delay(400);
        Assert.False(raised);
    }
}
