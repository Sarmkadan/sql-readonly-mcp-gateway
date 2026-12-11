namespace SqlReadonlyMcpGateway.Tests;

public class StatementGuardTests
{
    internal static SqlPolicy Policy(SqlDialect dialect = SqlDialect.Sqlite) => PolicyProvider.Parse($"""
        dialect: {dialect.ToString().ToLowerInvariant()}
        connectionString: "Data Source=x"
        schemas:
          - name: {(dialect == SqlDialect.Postgres ? "public" : dialect == SqlDialect.SqlServer ? "dbo" : "main")}
            tables:
              - name: users
                columns: [id, name, email]
                masked: [email]
              - name: orders
        """);

    internal static SchemaCatalog Catalog(string schema = "main") => new(
    [
        new ColumnInfo(schema, "users", "id", "INTEGER", null),
        new ColumnInfo(schema, "users", "name", "TEXT", null),
        new ColumnInfo(schema, "users", "email", "TEXT", null),
        new ColumnInfo(schema, "users", "password_hash", "TEXT", null),
        new ColumnInfo(schema, "orders", "id", "INTEGER", null),
        new ColumnInfo(schema, "orders", "user_id", "INTEGER", null),
        new ColumnInfo(schema, "orders", "total", "REAL", null),
    ]);

    [Theory]
    [InlineData("SELECT id, name FROM users")]
    [InlineData("select id from users where name = 'x';")]
    [InlineData("SELECT u.id, o.total FROM users u JOIN orders o ON o.user_id = u.id WHERE o.total > 10")]
    [InlineData("WITH big AS (SELECT user_id, sum(total) AS s FROM orders GROUP BY user_id) SELECT * FROM big WHERE s > 5")]
    [InlineData("SELECT count(*) FROM orders")]
    [InlineData("SELECT id FROM main.users ORDER BY id LIMIT 5")]
    [InlineData("SELECT email FROM users")]
    [InlineData("SELECT u.email AS email, u.id FROM users u")]
    [InlineData("SELECT * FROM orders")]
    [InlineData("SELECT id FROM users WHERE id IN (SELECT user_id FROM orders)")]
    [InlineData("SELECT name FROM users -- trailing comment with ; DROP TABLE users")]
    [InlineData("SELECT 'it''s; DELETE' AS s FROM orders")]
    public void Allows_safe_selects(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
    }

    [Fact]
    public void Reports_referenced_tables()
    {
        var result = StatementGuard.Check("SELECT u.id FROM users u, orders o WHERE o.user_id = u.id", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal(["users", "orders"], result.Tables.Select(t => t.Table));
    }

    [Fact]
    public void Rejects_unknown_table()
    {
        var result = StatementGuard.Check("SELECT k, v FROM secrets", Policy(), Catalog());
        Assert.False(result.Allowed);
        Assert.Contains("secrets", result.Reason);
    }

    [Fact]
    public void Parenthesised_join_reports_all_tables()
    {
        var result = StatementGuard.Check("SELECT u.id FROM (users u JOIN orders o ON o.user_id = u.id)", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal(["users", "orders"], result.Tables.Select(t => t.Table));
    }

    [Fact]
    public void Derived_table_in_parentheses_still_allowed()
    {
        var result = StatementGuard.Check("SELECT d.id FROM (SELECT id FROM orders) d", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
    }

    [Fact]
    public void Deeply_nested_from_is_rejected_without_crash()
    {
        var sql = "SELECT id FROM " + new string('(', 100) + "users" + new string(')', 100);
        var result = StatementGuard.Check(sql, Policy(), Catalog());
        Assert.False(result.Allowed);
        Assert.Contains("nested", result.Reason);
    }

    [Fact]
    public void Rejects_denied_column_even_without_star()
    {
        var result = StatementGuard.Check("SELECT id, password_hash FROM users", Policy(), Catalog());
        Assert.False(result.Allowed);
        Assert.Contains("password_hash", result.Reason);
    }

    [Fact]
    public void Rejects_star_on_column_restricted_table()
    {
        Assert.False(StatementGuard.Check("SELECT * FROM users", Policy(), Catalog()).Allowed);
        Assert.False(StatementGuard.Check("SELECT u.* FROM users u", Policy(), Catalog()).Allowed);
    }

    [Fact]
    public void Multiplication_is_not_mistaken_for_star()
    {
        var result = StatementGuard.Check("SELECT id * 2 AS twice FROM users", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
    }

    [Fact]
    public void Extract_from_inside_function_is_not_a_table_reference()
    {
        var result = StatementGuard.Check("SELECT extract(year FROM created_at) AS y FROM orders", Policy(SqlDialect.Postgres), Catalog("public"));
        Assert.True(result.Allowed, result.Reason);
    }

    [Fact]
    public void Policy_denied_functions_extend_builtins()
    {
        var policy = Policy();
        policy.DeniedFunctions.Add("upper");
        Assert.False(StatementGuard.Check("SELECT upper(name) FROM users", policy, Catalog()).Allowed);
    }

    [Fact]
    public void Sql_server_bracket_identifiers_resolve_to_tables()
    {
        var result = StatementGuard.Check("SELECT TOP 5 [id], [name] FROM [dbo].[users]", Policy(SqlDialect.SqlServer), Catalog("dbo"));
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal(new TableRef("dbo", "users"), result.Tables.Single());
    }

    [Theory]
    [InlineData("SELECT name FROM users ORDER BY email")]
    [InlineData("SELECT name FROM users WHERE email LIKE 'a%'")]
    [InlineData("SELECT lower(email) AS e FROM users")]
    [InlineData("SELECT email AS contact FROM users")]
    [InlineData("SELECT name FROM users UNION SELECT email FROM users")]
    [InlineData("WITH x(e) AS (SELECT email FROM users) SELECT e FROM x")]
    [InlineData("SELECT d.email FROM (SELECT email FROM users) d")]
    [InlineData("SELECT u.name FROM users u JOIN users v ON u.email = v.email")]
    [InlineData("SELECT name, count(*) FROM users GROUP BY name, email")]
    public void Masked_columns_cannot_be_used_as_oracles(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(), Catalog());
        Assert.False(result.Allowed, $"expected rejection: {sql}");
    }

    [Fact]
    public void Masked_column_passes_through_cte_under_own_name()
    {
        var result = StatementGuard.Check("WITH x AS (SELECT id, email FROM users) SELECT id, email FROM x", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
    }

    [Theory]
    [InlineData(SqlDialect.Sqlite, "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 5) SELECT x FROM c")]
    [InlineData(SqlDialect.SqlServer, "WITH c AS (SELECT 1 AS x UNION ALL SELECT x + 1 FROM c WHERE x < 5) SELECT x FROM c")]
    [InlineData(SqlDialect.Postgres, "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 5) SELECT x FROM c")]
    [InlineData(SqlDialect.Sqlite, "WITH a AS (SELECT id FROM users), b AS (SELECT id FROM a) SELECT id FROM b")]
    [InlineData(SqlDialect.Sqlite, "WITH big AS (SELECT user_id, sum(total) AS s FROM orders GROUP BY user_id) SELECT * FROM big WHERE s > 5")]
    public void Cte_references_inside_scope_are_allowed(SqlDialect dialect, string sql)
    {
        var schema = dialect == SqlDialect.Postgres ? "public" : dialect == SqlDialect.SqlServer ? "dbo" : "main";
        var result = StatementGuard.Check(sql, Policy(dialect), Catalog(schema));
        Assert.True(result.Allowed, result.Reason);
    }

    [Theory]
    [InlineData("SELECT id FROM users")]
    [InlineData("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id")]
    public void SqlServer_rejects_unqualified_table_names(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(SqlDialect.SqlServer), Catalog("dbo"));
        Assert.False(result.Allowed);
        Assert.Equal("SQL Server requires schema-qualified table names (for example dbo.users).", result.Reason);
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.users")]
    [InlineData("WITH u AS (SELECT id FROM dbo.users) SELECT id FROM u")]
    public void SqlServer_allows_qualified_and_cte_names(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(SqlDialect.SqlServer), Catalog("dbo"));
        Assert.True(result.Allowed, result.Reason);
    }

    [Theory]
    [InlineData(SqlDialect.Sqlite, "SELECT id FROM users")]
    [InlineData(SqlDialect.Postgres, "SELECT id FROM users")]
    public void Unqualified_names_stay_allowed_outside_sql_server(SqlDialect dialect, string sql)
    {
        var schema = dialect == SqlDialect.Postgres ? "public" : "main";
        var result = StatementGuard.Check(sql, Policy(dialect), Catalog(schema));
        Assert.True(result.Allowed, result.Reason);
    }

    [Theory]
    [InlineData(SqlDialect.Sqlite)]
    [InlineData(SqlDialect.Postgres)]
    [InlineData(SqlDialect.SqlServer)]
    public void Replace_function_is_allowed(SqlDialect dialect)
    {
        var schema = dialect == SqlDialect.Postgres ? "public" : dialect == SqlDialect.SqlServer ? "dbo" : "main";
        var table = dialect == SqlDialect.SqlServer ? "dbo.users" : "users";
        var result = StatementGuard.Check($"SELECT replace(name, 'a', 'b') AS n FROM {table}", Policy(dialect), Catalog(schema));
        Assert.True(result.Allowed, result.Reason);
    }

    [Fact]
    public void Count_star_and_multiplication_still_allowed()
    {
        foreach (var sql in new[] { "SELECT count(*) FROM users", "SELECT id * 2 AS twice FROM users", "SELECT * FROM orders" })
        {
            var result = StatementGuard.Check(sql, Policy(), Catalog());
            Assert.True(result.Allowed, $"{sql}: {result.Reason}");
        }
    }

    [Fact]
    public void Same_named_column_in_other_table_does_not_undeny()
    {
        var catalog = new SchemaCatalog(
        [
            new ColumnInfo("main", "users", "id", "INTEGER", null),
            new ColumnInfo("main", "users", "name", "TEXT", null),
            new ColumnInfo("main", "users", "email", "TEXT", null),
            new ColumnInfo("main", "users", "created_at", "TEXT", null),
            new ColumnInfo("main", "orders", "id", "INTEGER", null),
            new ColumnInfo("main", "orders", "user_id", "INTEGER", null),
            new ColumnInfo("main", "orders", "created_at", "TEXT", null),
        ]);

        var joined = StatementGuard.Check(
            "SELECT u.created_at FROM users u JOIN orders o ON o.user_id = u.id", Policy(), catalog);
        Assert.False(joined.Allowed);
        Assert.Contains("created_at", joined.Reason);
        Assert.Contains("users", joined.Reason);

        var orderOnly = StatementGuard.Check("SELECT created_at FROM orders", Policy(), catalog);
        Assert.True(orderOnly.Allowed, orderOnly.Reason);
    }

    [Fact]
    public void Allowlisted_table_missing_from_catalog_is_rejected()
    {
        var catalog = new SchemaCatalog(
        [
            new ColumnInfo("main", "orders", "id", "INTEGER", null),
            new ColumnInfo("main", "orders", "user_id", "INTEGER", null),
        ]);

        var result = StatementGuard.Check("SELECT id FROM users", Policy(), catalog);
        Assert.False(result.Allowed);
        Assert.Contains("could not be verified", result.Reason);
    }

    [Fact]
    public void Wildcard_in_subquery_over_masked_table_is_rejected()
    {
        var policy = PolicyProvider.Parse("""
            dialect: sqlite
            connectionString: "Data Source=x"
            schemas:
              - name: main
                tables:
                  - name: orders
                    masked: [total]
            """);

        Assert.False(StatementGuard.Check("WITH d(a, b, c) AS (SELECT * FROM orders) SELECT c FROM d", policy, Catalog()).Allowed);
        Assert.True(StatementGuard.Check("SELECT * FROM orders", policy, Catalog()).Allowed);
    }

    [Theory]
    [InlineData("SELECT * FROM orders UNION ALL SELECT * FROM users")]
    [InlineData("SELECT * FROM users UNION SELECT * FROM orders")]
    [InlineData("SELECT * FROM orders EXCEPT SELECT * FROM users")]
    [InlineData("SELECT * FROM orders INTERSECT SELECT * FROM users")]
    [InlineData("SELECT o.* FROM orders o UNION ALL SELECT u.* FROM users u")]
    [InlineData("SELECT id FROM orders UNION ALL SELECT main.users.* FROM users")]
    public void Wildcard_in_set_operation_over_masked_table_is_rejected(string sql)
    {
        var result = StatementGuard.Check(sql, UnlistedMaskedPolicy(), Catalog());
        Assert.False(result.Allowed, $"guard allowed: {sql}");
        Assert.Contains("cannot be combined with UNION, EXCEPT or INTERSECT", result.Reason);
    }

    [Theory]
    [InlineData("SELECT * FROM users")]
    [InlineData("SELECT id, name FROM users UNION SELECT id, user_id FROM orders")]
    [InlineData("SELECT * FROM orders UNION SELECT * FROM orders")]
    [InlineData("SELECT count(*) FROM users UNION ALL SELECT count(*) FROM orders")]
    public void Wildcard_without_set_operation_or_over_unmasked_tables_is_allowed(string sql)
    {
        var result = StatementGuard.Check(sql, UnlistedMaskedPolicy(), Catalog());
        Assert.True(result.Allowed, $"{sql}: {result.Reason}");
    }

    private static SqlPolicy UnlistedMaskedPolicy() => PolicyProvider.Parse("""
        dialect: sqlite
        connectionString: "Data Source=x"
        schemas:
          - name: main
            tables:
              - name: users
                masked: [email]
              - name: orders
        """);

    [Theory]
    [InlineData("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id, secrets")]
    [InlineData("SELECT u.id FROM users u CROSS JOIN orders o, secrets")]
    [InlineData("SELECT u.id FROM users u JOIN orders o USING (id), secrets")]
    [InlineData("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id, users u2, secrets")]
    public void Comma_join_after_explicit_join_is_checked(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(), Catalog());
        Assert.False(result.Allowed, $"guard allowed: {sql}");
        Assert.Contains("Table 'secrets' is not allowed", result.Reason);
    }

    [Fact]
    public void Comma_join_after_explicit_join_reports_its_tables()
    {
        var result = StatementGuard.Check("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id, orders o2", Policy(), Catalog());
        Assert.True(result.Allowed, result.Reason);
        Assert.Equal(["users", "orders", "orders"], result.Tables.Select(t => t.Table));
    }

    [Theory]
    [InlineData("SELECT u.id FROM users u JOIN orders o ON o.user_id IN (1,2,3) WHERE u.id > 1")]
    [InlineData("SELECT coalesce(a, b) FROM users JOIN orders ON 1=1")]
    [InlineData("SELECT u.id FROM users u JOIN orders o ON o.user_id = u.id ORDER BY u.id, o.total")]
    public void Commas_inside_parentheses_or_after_clauses_are_not_table_lists(string sql)
    {
        var result = StatementGuard.Check(sql, Policy(), Catalog());
        Assert.True(result.Allowed, $"{sql}: {result.Reason}");
    }
}
