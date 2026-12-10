using System.Text;

namespace SqlReadonlyMcpGateway;

public enum SqlTokenKind
{
    Word,
    QuotedIdentifier,
    StringLiteral,
    Number,
    Symbol,
    Parameter,
}

public readonly record struct SqlToken(SqlTokenKind Kind, string Text, int Position)
{
    public bool IsWord(string word) => Kind == SqlTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

    public bool IsSymbol(string symbol) => Kind == SqlTokenKind.Symbol && Text == symbol;

    public bool IsIdentifier => Kind is SqlTokenKind.Word or SqlTokenKind.QuotedIdentifier;
}

/// <summary>
/// Dialect-aware SQL lexer. Comments are dropped; quoting rules follow the target engine
/// (dollar quotes and E'' strings for PostgreSQL, brackets for SQL Server and SQLite, backticks for SQLite).
/// Malformed input such as an unterminated string or comment throws <see cref="SqlSyntaxException"/>.
/// </summary>
public static class SqlTokenizer
{
    public static List<SqlToken> Tokenize(string sql, SqlDialect dialect)
    {
        var tokens = new List<SqlToken>();
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c) || c == '\0')
            {
                i++;
                continue;
            }

            if (c == '-' && Peek(sql, i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && Peek(sql, i + 1) == '*')
            {
                i = SkipBlockComment(sql, i, nested: dialect != SqlDialect.Sqlite);
                continue;
            }

            var start = i;
            if (dialect == SqlDialect.Postgres && (c == 'E' || c == 'e') && Peek(sql, i + 1) == '\'')
            {
                i = ReadQuoted(sql, i + 1, '\'', backslashEscapes: true, out var text);
                tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, text, start));
                continue;
            }

            if ((c == 'N' || c == 'n') && Peek(sql, i + 1) == '\'' && dialect == SqlDialect.SqlServer)
            {
                i = ReadQuoted(sql, i + 1, '\'', backslashEscapes: false, out var text);
                tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, text, start));
                continue;
            }

            if (char.IsLetter(c) || c == '_' || c == '#' && dialect == SqlDialect.SqlServer)
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$' || sql[i] == '#'))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Word, sql[start..i], start));
                continue;
            }

            if (char.IsDigit(c) || c == '.' && char.IsDigit(Peek(sql, i + 1)))
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Number, sql[start..i], start));
                continue;
            }

            switch (c)
            {
                case '\'':
                    {
                        i = ReadQuoted(sql, i, '\'', backslashEscapes: false, out var text);
                        tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, text, start));
                        continue;
                    }

                case '"':
                    {
                        i = ReadQuoted(sql, i, '"', backslashEscapes: false, out var text);
                        tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, text, start));
                        continue;
                    }

                case '[' when dialect != SqlDialect.Postgres:
                    {
                        i = ReadQuoted(sql, i, ']', backslashEscapes: false, out var text);
                        tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, text, start));
                        continue;
                    }

                case '`' when dialect == SqlDialect.Sqlite:
                    {
                        i = ReadQuoted(sql, i, '`', backslashEscapes: false, out var text);
                        tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, text, start));
                        continue;
                    }

                case '$' when dialect == SqlDialect.Postgres:
                    {
                        if (char.IsDigit(Peek(sql, i + 1)))
                        {
                            i++;
                            while (i < sql.Length && char.IsDigit(sql[i]))
                            {
                                i++;
                            }

                            tokens.Add(new SqlToken(SqlTokenKind.Parameter, sql[start..i], start));
                            continue;
                        }

                        i = ReadDollarQuoted(sql, i, out var text);
                        tokens.Add(new SqlToken(SqlTokenKind.StringLiteral, text, start));
                        continue;
                    }

                case '@' or ':' when (char.IsLetter(Peek(sql, i + 1)) || c == '@' && Peek(sql, i + 1) == '@') && Peek(sql, i - 1) != ':':
                    {
                        i++;
                        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '@'))
                        {
                            i++;
                        }

                        tokens.Add(new SqlToken(SqlTokenKind.Parameter, sql[start..i], start));
                        continue;
                    }

                default:
                    break;
            }

            var two = i + 1 < sql.Length ? sql.Substring(i, 2) : null;
            if (two is "::" or "<>" or "<=" or ">=" or "!=" or "||" or "->" or "@>" or "<@")
            {
                i += 2;
                tokens.Add(new SqlToken(SqlTokenKind.Symbol, two, start));
                continue;
            }

            i++;
            tokens.Add(new SqlToken(SqlTokenKind.Symbol, c.ToString(), start));
        }

        return tokens;
    }

    private static char Peek(string s, int i) => i >= 0 && i < s.Length ? s[i] : '\0';

    private static int SkipBlockComment(string sql, int i, bool nested)
    {
        var depth = 0;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && Peek(sql, i + 1) == '*')
            {
                depth = nested ? depth + 1 : 1;
                i += 2;
                continue;
            }

            if (sql[i] == '*' && Peek(sql, i + 1) == '/')
            {
                depth--;
                i += 2;
                if (depth == 0)
                {
                    return i;
                }

                continue;
            }

            i++;
        }

        throw new SqlSyntaxException("Unterminated block comment.");
    }

    private static int ReadQuoted(string sql, int i, char close, bool backslashEscapes, out string text)
    {
        var sb = new StringBuilder();
        i++;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (backslashEscapes && c == '\\' && i + 1 < sql.Length)
            {
                sb.Append(sql[i + 1]);
                i += 2;
                continue;
            }

            if (c == close)
            {
                if (Peek(sql, i + 1) == close)
                {
                    sb.Append(close);
                    i += 2;
                    continue;
                }

                text = sb.ToString();
                return i + 1;
            }

            sb.Append(c);
            i++;
        }

        throw new SqlSyntaxException($"Unterminated quoted text starting with '{(close == ']' ? '[' : close)}'.");
    }

    private static int ReadDollarQuoted(string sql, int i, out string text)
    {
        var tagEnd = i + 1;
        while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
        {
            tagEnd++;
        }

        if (tagEnd >= sql.Length || sql[tagEnd] != '$')
        {
            throw new SqlSyntaxException("Unexpected '$' in SQL text.");
        }

        var tag = sql[i..(tagEnd + 1)];
        var bodyStart = tagEnd + 1;
        var close = sql.IndexOf(tag, bodyStart, StringComparison.Ordinal);
        if (close < 0)
        {
            throw new SqlSyntaxException("Unterminated dollar-quoted string.");
        }

        text = sql[bodyStart..close];
        return close + tag.Length;
    }
}

public sealed class SqlSyntaxException : Exception
{
    public SqlSyntaxException(string message)
        : base(message)
    {
    }

    public SqlSyntaxException()
    {
    }

    public SqlSyntaxException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
