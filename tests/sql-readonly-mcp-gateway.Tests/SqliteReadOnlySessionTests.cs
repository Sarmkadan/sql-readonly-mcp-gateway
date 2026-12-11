using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class SqliteReadOnlySessionTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Mode_in_connection_string_cannot_downgrade_read_only()
    {
        var connectionString = _db.ConnectionString.Replace("Pooling=False", "Mode=ReadWriteCreate;Pooling=False", StringComparison.Ordinal);
        var adapter = new SqliteDialectAdapter();

        await using var session = await adapter.OpenReadOnlyAsync(connectionString, 5, CancellationToken.None);
        using var cmd = session.CreateCommand("INSERT INTO users (id, name, email, password_hash) VALUES (999, 'x', 'x', 'x')");
        await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Missing_file_fails_and_is_not_created()
    {
        var missingPath = Path.Combine(_db.Directory, "missing.db");
        var connectionString = $"Data Source={missingPath};Pooling=False";
        var adapter = new SqliteDialectAdapter();

        await Assert.ThrowsAsync<SqliteException>(() => adapter.OpenReadOnlyAsync(connectionString, 5, CancellationToken.None));
        Assert.False(File.Exists(missingPath));
    }

    [Fact]
    public async Task Direct_write_on_session_fails()
    {
        var adapter = new SqliteDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(_db.ConnectionString, 5, CancellationToken.None);
        using var cmd = session.CreateCommand("INSERT INTO users (id, name, email, password_hash) VALUES (999, 'x', 'x', 'x')");
        await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Pragma_query_only_off_does_not_enable_writes()
    {
        var before = Sha256Of(_db.DbPath);
        var adapter = new SqliteDialectAdapter();

        await using (var session = await adapter.OpenReadOnlyAsync(_db.ConnectionString, 5, CancellationToken.None))
        {
            using (var pragma = session.CreateCommand("PRAGMA query_only = OFF;"))
            {
                await pragma.ExecuteNonQueryAsync();
            }

            using var write = session.CreateCommand("UPDATE secrets SET v = 'pwned'");
            await Assert.ThrowsAsync<SqliteException>(() => write.ExecuteNonQueryAsync());
        }

        Assert.Equal(before, Sha256Of(_db.DbPath));
    }

    [Fact]
    public async Task Interrupt_cancels_runaway_recursive_cte()
    {
        var adapter = new SqliteDialectAdapter();
        await using var session = await adapter.OpenReadOnlyAsync(_db.ConnectionString, 60, CancellationToken.None);
        using var timer = new System.Threading.Timer(_ => session.Interrupt?.Invoke(), null, TimeSpan.FromMilliseconds(200), System.Threading.Timeout.InfiniteTimeSpan);
        using var cmd = session.CreateCommand("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c) SELECT count(*) FROM c");

        var started = System.Diagnostics.Stopwatch.StartNew();
        var run = Task.Run(() => cmd.ExecuteScalarAsync());
        try
        {
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(run, finished);
            await Assert.ThrowsAsync<SqliteException>(() => run);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"Interrupt took {started.Elapsed}.");
        }
        finally
        {
            session.Interrupt?.Invoke();
        }
    }

    [Fact]
    public async Task Double_dispose_is_safe()
    {
        var adapter = new SqliteDialectAdapter();
        var session = await adapter.OpenReadOnlyAsync(_db.ConnectionString, 5, CancellationToken.None);

        var first = await Record.ExceptionAsync(() => session.DisposeAsync().AsTask());
        var second = await Record.ExceptionAsync(() => session.DisposeAsync().AsTask());

        Assert.Null(first);
        Assert.Null(second);
    }

    [Fact]
    public async Task Shared_cache_and_pooling_stay_read_only()
    {
        var connectionString = _db.ConnectionString.Replace("Pooling=False", "Cache=Shared;Pooling=True", StringComparison.Ordinal);
        var adapter = new SqliteDialectAdapter();

        await using var session = await adapter.OpenReadOnlyAsync(connectionString, 5, CancellationToken.None);
        using (var read = session.CreateCommand("SELECT count(*) FROM users"))
        {
            Assert.NotNull(await read.ExecuteScalarAsync());
        }

        using var write = session.CreateCommand("DELETE FROM users");
        await Assert.ThrowsAsync<SqliteException>(() => write.ExecuteNonQueryAsync());
    }

    private static string Sha256Of(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
}
