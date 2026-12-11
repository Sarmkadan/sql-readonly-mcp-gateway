using System.Text;

namespace SqlReadonlyMcpGateway.Tests;

/// <summary>
/// Seeded property-style checks for <see cref="StatementGuard"/> and <see cref="SqlTokenizer"/>. Inputs come from small
/// hand-written generators driven by <see cref="Random"/> with a fixed seed, so every failure replays from its seed and
/// iteration index, which the assertion messages carry.
/// </summary>
public class GuardPropertyTests
{
    private const int Iterations = 200;

    private static readonly string[] ForbiddenStatements =
    [
        "DROP TABLE users",
        "DELETE FROM users",
        "UPDATE users SET name = 'x'",
        "INSERT INTO users (id) VALUES (1)",
        "PRAGMA table_info(users)",
        "ATTACH DATABASE 'x.db' AS x",
        "CREATE TABLE t (a INTEGER)",
        "VACUUM",
        "SET search_path = x",
        "BEGIN",
        "EXEC xp_cmdshell 'dir'",
        "COPY users TO '/tmp/x'",
        "SELECT 1 FROM secrets",
        "SELECT * INTO backup FROM users",
        "TRUNCATE users",
        "GRANT SELECT ON users TO x",
        "CALL p()",
        "DO $$ BEGIN END $$",
        "WITH x AS (DELETE FROM users) SELECT 1",
    ];

    private static readonly string[] Separators = [";", " ;", "\n;", " /* c */ ;", " -- c\n;", "\t;\r\n"];

    private static readonly string[] CommentFragments =
    [
        "DROP TABLE users", ";", "'", "\"", "--", "/", "*", " ", "SELECT", "(", ")", "`", "[", "$$", "E'", "N'", "]",
    ];

    private static readonly string[] LiteralFragments =
    [
        "'", "''", "\"", ";", "--", "/*", "*/", "\\", "\\'", "DROP TABLE users", "DELETE", "$$", "$tag$", "]", "[", "`",
        " ", "\n", "\t", "\r", "U&'", "E'", "N'", "?", "@p", ":x", "::regclass", "(", ")", ",", "é", "中", "\0", "x",
        "SELECT",
    ];

    private static readonly string[] SqlFragments =
    [
        "SELECT", "FROM", "WHERE", "WITH", "RECURSIVE", "AS", "NOT", "MATERIALIZED", "(", ")", ",", ".", "*", "=", ";",
        "::", "regclass", "regproc", "CAST", "JOIN", "LEFT", "ON", "USING", "APPLY", "UNION", "EXCEPT", "INTERSECT",
        "ALL", "DISTINCT", "TOP", "OVER", "FILTER", "LATERAL", "ONLY", "users", "orders", "main", "dbo", "public", "t",
        "u", "id", "name", "email", "count", "pg_sleep", "sleep", "$1", "$$", "$tag$", "$", "E'", "N'", "U&'", "U&\"",
        "'x'", "\"q\"", "[b]", "`c`", "@p", "@@v", ":n", "?1", "?", "0x1f", "1e+", "1.5", ".5", "/*", "*/", "--", "\n",
        "/**/", "#tmp", "ORDER", "BY", "LIMIT", "GROUP", "HAVING", "CASE", "WHEN", "THEN", "END", "IN", "EXISTS",
        "VALUES", "SET", "INTO", "DELETE", "DROP", "xp_cmdshell", "sp_executesql", "{", "}", "\\", "'", "\"",
    ];

    private static readonly char[] RandomTextSymbols =
        "'\"`[]$@:?/*-\\&;(),.+#_eExX0123456789 \n\r\t\0".ToCharArray();

    public static TheoryData<SqlDialect, int> DialectSeeds => new()
    {
        { SqlDialect.Sqlite, 20261211 },
        { SqlDialect.Postgres, 20261212 },
        { SqlDialect.SqlServer, 20261213 },
    };

    [Theory]
    [MemberData(nameof(DialectSeeds))]
    public void Allowed_select_followed_by_forbidden_statement_is_rejected(SqlDialect dialect, int seed)
    {
        var rnd = new Random(seed);
        var schema = Schema(dialect);
        var policy = StatementGuardTests.Policy(dialect);
        var catalog = StatementGuardTests.Catalog(schema);
        for (var i = 0; i < Iterations; i++)
        {
            var query = string.Join(" ", RandomSelect(rnd, schema));
            Assert.True(StatementGuard.Check(query, policy, catalog).Allowed, Context(seed, i, query));

            var combined = query + Separators[rnd.Next(Separators.Length)] + ForbiddenStatements[rnd.Next(ForbiddenStatements.Length)];
            Assert.False(StatementGuard.Check(combined, policy, catalog).Allowed, Context(seed, i, combined));
        }
    }

    [Theory]
    [MemberData(nameof(DialectSeeds))]
    public void Comments_and_whitespace_between_tokens_never_change_verdict(SqlDialect dialect, int seed)
    {
        var rnd = new Random(seed);
        var schema = Schema(dialect);
        var policy = StatementGuardTests.Policy(dialect);
        var catalog = StatementGuardTests.Catalog(schema);
        for (var i = 0; i < Iterations; i++)
        {
            var pieces = i % 2 == 0
                ? RandomSelect(rnd, schema)
                : ForbiddenStatements[rnd.Next(ForbiddenStatements.Length)].Split(' ').ToList();
            var expected = StatementGuard.Check(string.Join(" ", pieces), policy, catalog).Allowed;

            for (var k = 0; k < 4; k++)
            {
                var perturbed = Perturb(pieces, rnd);
                Assert.Equal(expected, StatementGuard.Check(perturbed, policy, catalog).Allowed);
            }
        }
    }

    [Theory]
    [MemberData(nameof(DialectSeeds))]
    public void Escaped_string_literal_content_never_changes_verdict(SqlDialect dialect, int seed)
    {
        var rnd = new Random(seed);
        var schema = Schema(dialect);
        var policy = StatementGuardTests.Policy(dialect);
        var catalog = StatementGuardTests.Catalog(schema);
        for (var i = 0; i < Iterations; i++)
        {
            var literal = QuoteLiteral(RandomLiteralContent(rnd), dialect, rnd);
            var query = $"SELECT t.id, {literal} AS s FROM {schema}.users t WHERE t.name <> {literal}";
            Assert.True(StatementGuard.Check(query, policy, catalog).Allowed, Context(seed, i, query));
        }
    }

    [Theory]
    [MemberData(nameof(DialectSeeds))]
    public void Tokenizer_throws_only_SqlSyntaxException_on_random_input(SqlDialect dialect, int seed)
    {
        var rnd = new Random(seed);
        for (var i = 0; i < Iterations * 10; i++)
        {
            var input = RandomText(rnd);
            var ex = Record.Exception(() => SqlTokenizer.Tokenize(input, dialect));
            Assert.True(ex is null or SqlSyntaxException, Context(seed, i, Hex(input)) + $" {ex}");
        }
    }

    [Theory]
    [MemberData(nameof(DialectSeeds))]
    public void Guard_check_never_throws_on_random_input(SqlDialect dialect, int seed)
    {
        var rnd = new Random(seed);
        var policy = StatementGuardTests.Policy(dialect);
        var catalog = StatementGuardTests.Catalog(Schema(dialect));
        for (var i = 0; i < Iterations * 5; i++)
        {
            var input = rnd.Next(2) == 0 ? RandomText(rnd) : RandomTokenSoup(rnd);
            var useCatalog = rnd.Next(2) == 0;
            var ex = Record.Exception(() => StatementGuard.Check(input, policy, useCatalog ? catalog : null));
            Assert.True(ex is null, Context(seed, i, Hex(input)) + $" {ex}");
        }
    }

    private static string Schema(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Postgres => "public",
        SqlDialect.SqlServer => "dbo",
        _ => "main",
    };

    private static string Context(int seed, int iteration, string detail) =>
        $"seed={seed} iteration={iteration} input={detail}";

    private static string Hex(string text) => Convert.ToHexString(Encoding.Unicode.GetBytes(text));

    /// <summary>Builds an allowed SELECT over the policy tables as separate tokens, always qualified with the dialect schema.</summary>
    private static List<string> RandomSelect(Random rnd, string schema)
    {
        List<string[]> candidates;
        List<string> from;
        if (rnd.Next(3) == 0)
        {
            candidates = [["t", "id"], ["t", "name"], ["o", "total"], ["o", "user_id"]];
            from = ["FROM", schema, ".", "users", "t", "JOIN", schema, ".", "orders", "o", "ON", "o", ".", "user_id", "=", "t", ".", "id"];
        }
        else
        {
            var table = rnd.Next(2) == 0 ? "users" : "orders";
            candidates = table == "users"
                ? [["t", "id"], ["t", "name"], ["t", "email"]]
                : [["t", "id"], ["t", "user_id"], ["t", "total"]];
            from = ["FROM", schema, ".", table, "t"];
        }

        var pieces = new List<string> { "SELECT" };
        if (rnd.Next(4) == 0)
        {
            pieces.Add("DISTINCT");
        }

        var projected = 1 + rnd.Next(3);
        for (var k = 0; k < projected; k++)
        {
            if (k > 0)
            {
                pieces.Add(",");
            }

            var column = candidates[rnd.Next(candidates.Count)];
            pieces.AddRange([column[0], ".", column[1]]);
        }

        pieces.AddRange(from);
        if (rnd.Next(2) == 0)
        {
            pieces.AddRange(["WHERE", "t", ".", "id", ">=", rnd.Next(10).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (rnd.Next(3) == 0)
        {
            pieces.AddRange(["ORDER", "BY", "t", ".", "id"]);
        }

        if (rnd.Next(3) == 0)
        {
            pieces.AddRange(["LIMIT", rnd.Next(1, 50).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        return pieces;
    }

    /// <summary>Joins tokens with a random gap (whitespace, block or line comment) between each pair. Gaps never split a token.</summary>
    private static string Perturb(List<string> pieces, Random rnd)
    {
        var sb = new StringBuilder();
        for (var k = 0; k < pieces.Count; k++)
        {
            if (k > 0)
            {
                sb.Append(RandomGap(rnd));
            }

            sb.Append(pieces[k]);
        }

        return sb.ToString();
    }

    private static string RandomGap(Random rnd)
    {
        var sb = new StringBuilder(" ");
        var parts = 1 + rnd.Next(3);
        for (var p = 0; p < parts; p++)
        {
            switch (rnd.Next(5))
            {
                case 0:
                    sb.Append(' ');
                    break;
                case 1:
                    sb.Append("\r\n");
                    break;
                case 2:
                    sb.Append('\t');
                    break;
                case 3:
                    sb.Append(" /*").Append(RandomCommentBody(rnd, block: true)).Append("*/ ");
                    break;
                default:
                    sb.Append(" --").Append(RandomCommentBody(rnd, block: false)).Append('\n');
                    break;
            }
        }

        return sb.Append(' ').ToString();
    }

    private static string RandomCommentBody(Random rnd, bool block)
    {
        while (true)
        {
            var sb = new StringBuilder();
            var length = rnd.Next(12);
            for (var k = 0; k < length; k++)
            {
                if (rnd.Next(2) == 0)
                {
                    sb.Append(CommentFragments[rnd.Next(CommentFragments.Length)]);
                }
                else
                {
                    sb.Append((char)rnd.Next(0x20, 0x7F));
                }
            }

            var body = sb.ToString();
            // A block body must not open or close a comment itself, nor end in '/' (which would form "/*" before the closer).
            if (!block || !(body.Contains("/*", StringComparison.Ordinal) || body.Contains("*/", StringComparison.Ordinal) || body.EndsWith('/')))
            {
                return body;
            }
        }
    }

    private static string RandomLiteralContent(Random rnd)
    {
        var sb = new StringBuilder();
        var fragments = rnd.Next(9);
        for (var k = 0; k < fragments; k++)
        {
            sb.Append(rnd.Next(4) == 0 ? (char)rnd.Next(0x20, 0x7F) : LiteralFragments[rnd.Next(LiteralFragments.Length)]);
        }

        return sb.ToString();
    }

    /// <summary>Wraps content in a string literal using each dialect's escaping: doubled quotes, plus backslash escaping for PostgreSQL E'' strings.</summary>
    private static string QuoteLiteral(string content, SqlDialect dialect, Random rnd)
    {
        if (dialect == SqlDialect.Postgres && rnd.Next(2) == 0)
        {
            return "E'" + content.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";
        }

        return "'" + content.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    private static string RandomText(Random rnd)
    {
        var length = rnd.Next(121);
        var chars = new char[length];
        for (var k = 0; k < length; k++)
        {
            chars[k] = rnd.Next(4) switch
            {
                0 => RandomTextSymbols[rnd.Next(RandomTextSymbols.Length)],
                1 => (char)rnd.Next(256),
                _ => (char)rnd.Next(0x10000),
            };
        }

        return new string(chars);
    }

    private static string RandomTokenSoup(Random rnd)
    {
        var count = rnd.Next(41);
        var sb = new StringBuilder();
        for (var k = 0; k < count; k++)
        {
            if (rnd.Next(10) == 0)
            {
                sb.Append((char)rnd.Next(0x10000));
            }
            else
            {
                sb.Append(SqlFragments[rnd.Next(SqlFragments.Length)]);
            }

            sb.Append(rnd.Next(3) == 0 ? "" : " ");
        }

        return sb.ToString();
    }
}
