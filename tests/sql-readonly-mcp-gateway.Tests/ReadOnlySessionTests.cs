using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class ReadOnlySessionTests
{
    [Fact]
    public async Task Create_command_applies_timeout_text_and_transaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var session = new ReadOnlySession(connection, transaction, 7);

        await using var command = session.CreateCommand("SELECT 1");

        Assert.Equal(7, command.CommandTimeout);
        Assert.Equal("SELECT 1", command.CommandText);
        Assert.Same(transaction, command.Transaction);
    }

    [Fact]
    public async Task Dispose_rolls_back_work()
    {
        var database = $"file:readonly-session-{Guid.NewGuid():N}?mode=memory&cache=shared";

        // Keeps the shared in-memory database alive after the session's connection closes.
        await using var keeper = new SqliteConnection($"Data Source={database}");
        await keeper.OpenAsync();

        var connection = new SqliteConnection($"Data Source={database}");
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        var session = new ReadOnlySession(connection, transaction, 5);

        await using (var create = session.CreateCommand("CREATE TABLE rolled_back (id INTEGER)"))
        {
            await create.ExecuteNonQueryAsync();
        }

        await using (var insert = session.CreateCommand("INSERT INTO rolled_back (id) VALUES (1)"))
        {
            await insert.ExecuteNonQueryAsync();
        }

        await session.DisposeAsync();

        await using var check = keeper.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'rolled_back'";
        Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Dispose_swallows_rollback_failure_and_still_closes_connection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var transaction = new ThrowingTransaction(connection, () => new FakeDbException());
        var session = new ReadOnlySession(connection, transaction, 5);

        await session.DisposeAsync();

        Assert.True(transaction.Disposed);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task Dispose_swallows_invalid_operation_from_rollback_and_still_closes_connection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var transaction = new ThrowingTransaction(connection, () => new InvalidOperationException("Transaction already completed."));
        var session = new ReadOnlySession(connection, transaction, 5);

        await session.DisposeAsync();

        Assert.True(transaction.Disposed);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task Session_without_transaction_disposes_connection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var session = new ReadOnlySession(connection, null, 5);

        await using (var command = session.CreateCommand("SELECT 1"))
        {
            Assert.Null(command.Transaction);
        }

        await session.DisposeAsync();

        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public void Interrupt_is_optional()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var session = new ReadOnlySession(connection, null, 5);

        Assert.Null(session.Interrupt);
        session.Interrupt?.Invoke();
    }

    [Theory]
    [InlineData(SqlDialect.Sqlite, typeof(SqliteDialectAdapter))]
    [InlineData(SqlDialect.Postgres, typeof(PostgresDialectAdapter))]
    [InlineData(SqlDialect.SqlServer, typeof(SqlServerDialectAdapter))]
    // (SqlDialect)99 is not a defined value. AdapterFor silently falls back to SQLite, which is pinned here as
    // current behaviour. A silent fallback for an unknown dialect is questionable: a throw would fail loudly instead.
    [InlineData((SqlDialect)99, typeof(SqliteDialectAdapter))]
    public void AdapterFor_returns_expected_types(SqlDialect dialect, Type expected)
    {
        var adapter = ReadOnlySession.AdapterFor(dialect);

        Assert.Equal(expected, adapter.GetType());
    }

    private sealed class FakeDbException : DbException
    {
        public FakeDbException()
            : base("Simulated rollback failure.")
        {
        }
    }

    /// <summary>A transaction whose rollback always throws the supplied exception; disposal is recorded.</summary>
    private sealed class ThrowingTransaction : DbTransaction
    {
        private readonly DbConnection _connection;
        private readonly Func<Exception> _rollbackFailure;

        public ThrowingTransaction(DbConnection connection, Func<Exception> rollbackFailure)
        {
            _connection = connection;
            _rollbackFailure = rollbackFailure;
        }

        public bool Disposed { get; private set; }

        protected override DbConnection? DbConnection => _connection;

        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw _rollbackFailure();

        public override Task RollbackAsync(CancellationToken cancellationToken = default) => Task.FromException(_rollbackFailure());

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
