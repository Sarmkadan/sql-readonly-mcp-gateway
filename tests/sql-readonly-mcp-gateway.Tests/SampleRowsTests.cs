namespace SqlReadonlyMcpGateway.Tests;

public sealed class SampleRowsTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("users")]
    [InlineData("main.users")]
    [InlineData("\"main\".\"users\"")]
    [InlineData("[main].[users]")]
    [InlineData("`users`")]
    [InlineData("  users  ")]
    [InlineData("MAIN.USERS")]
    public async Task Accepts_quoted_and_qualified_names(string table)
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.SampleRowsAsync(table, 2);
            Assert.Contains("| id | name | email |", text);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b.c")]
    [InlineData("users; DROP TABLE users")]
    [InlineData("users u")]
    [InlineData("\"unterminated")]
    public async Task Invalid_names_are_rejected_clearly(string table)
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.SampleRowsAsync(table, 2);
            Assert.StartsWith("Rejected:", text);
            Assert.Contains("not a valid table name", text);
        }
    }

    [Fact]
    public async Task Unlisted_table_is_rejected_with_normalised_name()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.Equal("Rejected: Table 'main.secrets' is not allowed by policy.", await service.SampleRowsAsync("\"main\".\"secrets\""));
        }
    }

    [Fact]
    public async Task Policy_table_missing_in_database_is_reported_and_audited()
    {
        _db.WritePolicy("");
        File.WriteAllText(_db.PolicyPath, File.ReadAllText(_db.PolicyPath).Replace("- name: orders", "- name: orders\n      - name: ghosts", StringComparison.Ordinal));
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.SampleRowsAsync("ghosts");
            Assert.Contains("was not found in the database", text);
            var line = Assert.Single(await File.ReadAllLinesAsync(_db.AuditPath));
            Assert.Contains("\"outcome\":\"error\"", line);
        }
    }

    [Fact]
    public async Task Row_count_is_clamped()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            Assert.Equal(1, CountDataRows(await service.SampleRowsAsync("users", 0)));
            Assert.Equal(10, CountDataRows(await service.SampleRowsAsync("users", 999)));
        }
    }

    private static int CountDataRows(string markdown) =>
        markdown.Split('\n').Count(l => l.StartsWith("| ", StringComparison.Ordinal)) - 1;
}
