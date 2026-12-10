namespace SqlReadonlyMcpGateway.Tests;

public sealed class PolicyProviderTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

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
    public void Invalid_limits_are_rejected(string yaml) =>
        Assert.Throws<InvalidOperationException>(() => PolicyProvider.Parse(yaml));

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
}
