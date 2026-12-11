using System.Text.RegularExpressions;

namespace SqlReadonlyMcpGateway.Tests;

/// <summary>
/// Positive regression corpus: analytical SQL that the guard accepts today, per dialect. Pins what legitimate queries
/// pass so that refactors of <see cref="StatementGuard"/> do not silently start rejecting them.
/// </summary>
public class LegitimateQueryCorpusTests
{
    private static readonly string[] AllowedTables = ["users", "orders"];

    public static TheoryData<string> SqliteQueries => Of(CommonCases("users", "orders", "INTEGER").Concat(
    [
        "SELECT id FROM users ORDER BY id LIMIT 5 OFFSET 10",
        "SELECT count(*) FILTER (WHERE total > 5) FROM orders",
        "SELECT id FROM users WHERE id IN (VALUES (1), (2))",
        "SELECT [id], [name] FROM [users]",
        "SELECT `id`, `name` FROM `users`",
        "SELECT replace(name, 'a', 'b') FROM users",
    ]));

    public static TheoryData<string> PostgresQueries => Of(CommonCases("users", "orders", "INTEGER").Concat(
    [
        "SELECT o.total::numeric FROM orders o",
        "SELECT id FROM users WHERE name ILIKE 'a%'",
        "SELECT DISTINCT ON (user_id) user_id, total FROM orders ORDER BY user_id",
        "SELECT id FROM users ORDER BY id FETCH FIRST 5 ROWS ONLY",
        "SELECT substring(name FROM 1 FOR 2) AS s FROM users",
        "SELECT trim(both ' ' FROM name) AS n FROM users",
        "SELECT id FROM orders o WHERE o.total IS DISTINCT FROM 5",
        "SELECT u.id, x.total FROM users u, LATERAL (SELECT total FROM orders o WHERE o.user_id = u.id LIMIT 1) x",
        "SELECT id FROM users WHERE id = ANY(ARRAY[1,2])",
        "SELECT id FROM orders WHERE total > 1 AND id > (SELECT min(id) FROM orders)",
        "SELECT $$it's$$ AS s FROM orders",
    ]));

    public static TheoryData<string> SqlServerQueries => Of(CommonCases("dbo.users", "dbo.orders", "INT").Concat(
    [
        "SELECT TOP (5) id FROM dbo.users ORDER BY id",
        "SELECT id FROM dbo.users WITH (NOLOCK)",
        "SELECT id FROM dbo.users ORDER BY id OFFSET 5 ROWS FETCH NEXT 5 ROWS ONLY",
        "SELECT u.id, x.total FROM dbo.users u CROSS APPLY (SELECT TOP 1 total FROM dbo.orders o WHERE o.user_id = u.id) x",
        "SELECT id FROM dbo.users WHERE name = N'Zoë'",
        "SELECT [u].[id] FROM [dbo].[users] AS [u]",
        "SELECT id FROM dbo.orders OPTION (RECOMPILE)",
        "SELECT id, name FROM dbo.users FOR JSON PATH",
    ]));

    /// <summary>Queries the guard rejects today. Each entry is a documented false rejection; a fix should flip it deliberately.</summary>
    public static TheoryData<SqlDialect, string> KnownFalseRejections => new()
    {
        // Reason today: "Keyword 'RELEASE' is not allowed in a read-only query." RELEASE is in ForbiddenKeywords and is matched
        // even when it is only a column alias.
        { SqlDialect.Sqlite, "SELECT id, total AS release FROM orders" },
    };

    [Theory]
    [MemberData(nameof(SqliteQueries))]
    public void Sqlite_legitimate_queries_are_allowed(string sql) => AssertAllowed(sql, SqlDialect.Sqlite);

    [Theory]
    [MemberData(nameof(PostgresQueries))]
    public void Postgres_legitimate_queries_are_allowed(string sql) => AssertAllowed(sql, SqlDialect.Postgres);

    [Theory]
    [MemberData(nameof(SqlServerQueries))]
    public void SqlServer_legitimate_queries_are_allowed(string sql) => AssertAllowed(sql, SqlDialect.SqlServer);

    [Theory]
    [MemberData(nameof(KnownFalseRejections))]
    public void Known_false_rejections_are_documented(SqlDialect dialect, string sql)
    {
        var result = StatementGuard.Check(sql, StatementGuardTests.Policy(dialect), StatementGuardTests.Catalog(SchemaFor(dialect)));
        Assert.False(result.Allowed, $"now accepted; move this case to the positive corpus: {sql}");
    }

    private static void AssertAllowed(string sql, SqlDialect dialect)
    {
        var result = StatementGuard.Check(sql, StatementGuardTests.Policy(dialect), StatementGuardTests.Catalog(SchemaFor(dialect)));
        Assert.True(result.Allowed, result.Reason);

        // WITH names are reported as references too; they are not real tables, so exclude them before checking.
        var cteNames = Regex.Matches(sql, @"(?:\bWITH|,)\s+(\w+)\s+AS\s*\(", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unexpected = result.Tables
            .Select(t => t.Table)
            .Where(name => !AllowedTables.Contains(name, StringComparer.OrdinalIgnoreCase) && !cteNames.Contains(name))
            .ToList();
        Assert.Empty(unexpected);
    }

    private static string SchemaFor(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Postgres => "public",
        SqlDialect.SqlServer => "dbo",
        _ => "main",
    };

    /// <summary>Cases whose text is the same on every dialect; <paramref name="users"/> and <paramref name="orders"/> carry the dialect's qualification.</summary>
    private static IEnumerable<string> CommonCases(string users, string orders, string intType) =>
    [
        $"SELECT name, row_number() OVER (PARTITION BY name ORDER BY id) AS rn FROM {users}",
        $"SELECT user_id, sum(total) AS s FROM {orders} GROUP BY user_id HAVING sum(total) > 10",
        $"SELECT CASE WHEN total > 10 THEN 'big' ELSE 'small' END AS size FROM {orders}",
        $"SELECT COALESCE(NULLIF(name, ''), 'n/a') AS n FROM {users}",
        $"SELECT CAST(total AS {intType}) AS t FROM {orders}",
        $"SELECT id FROM {users} EXCEPT SELECT user_id FROM {orders}",
        $"SELECT u.id FROM {users} AS u LEFT JOIN {orders} AS o ON o.user_id = u.id AND o.total > 0 WHERE o.id IS NULL",
        $"WITH a AS (SELECT user_id, total FROM {orders}), b AS (SELECT user_id, sum(total) AS s FROM a GROUP BY user_id) SELECT user_id, s FROM b",
        $"SELECT id FROM {users} WHERE name = 'DROP TABLE users; --'",
        $"SELECT u.id FROM {users} AS u WHERE EXISTS (SELECT 1 FROM {orders} AS o WHERE o.user_id = u.id)",
        $"SELECT id FROM {orders} WHERE total BETWEEN 1 AND 5 ORDER BY total DESC",
    ];

    private static TheoryData<string> Of(IEnumerable<string> sqls)
    {
        var data = new TheoryData<string>();
        foreach (var sql in sqls)
        {
            data.Add(sql);
        }

        return data;
    }
}
