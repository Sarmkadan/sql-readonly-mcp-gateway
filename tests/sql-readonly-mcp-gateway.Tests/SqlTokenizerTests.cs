namespace SqlReadonlyMcpGateway.Tests;

public class SqlTokenizerTests
{
    [Fact]
    public void Strips_comments_and_keeps_strings_opaque()
    {
        var tokens = SqlTokenizer.Tokenize("SELECT /* x; */ 'a;b' -- c;\n FROM t", SqlDialect.Sqlite);
        Assert.Equal(["SELECT", "a;b", "FROM", "t"], tokens.Select(t => t.Text));
        Assert.Equal(SqlTokenKind.StringLiteral, tokens[1].Kind);
    }

    [Fact]
    public void Postgres_dollar_quotes_and_escape_strings_are_single_tokens()
    {
        var tokens = SqlTokenizer.Tokenize("SELECT $tag$ ; DROP $tag$, E'\\' ;'", SqlDialect.Postgres);
        Assert.Equal(4, tokens.Count);
        Assert.Equal(" ; DROP ", tokens[1].Text);
        Assert.Equal("' ;", tokens[3].Text);
    }

    [Fact]
    public void Brackets_are_identifiers_in_sql_server_but_not_postgres()
    {
        Assert.Equal(SqlTokenKind.QuotedIdentifier, SqlTokenizer.Tokenize("[a b]", SqlDialect.SqlServer)[0].Kind);
        Assert.Equal(SqlTokenKind.Symbol, SqlTokenizer.Tokenize("arr[1]", SqlDialect.Postgres)[1].Kind);
    }

    [Fact]
    public void Doubled_quotes_are_unescaped()
    {
        var token = SqlTokenizer.Tokenize("\"we\"\"ird\"", SqlDialect.Sqlite).Single();
        Assert.Equal("we\"ird", token.Text);
    }

    [Fact]
    public void Number_does_not_swallow_following_keyword()
    {
        var tokens = SqlTokenizer.Tokenize("SELECT k,1FROM secrets", SqlDialect.SqlServer);
        Assert.Equal(["SELECT", "k", ",", "1", "FROM", "secrets"], tokens.Select(t => t.Text));
    }

    [Theory]
    [InlineData("1e5")]
    [InlineData("1.5e-3")]
    [InlineData("0x1F")]
    [InlineData(".5")]
    [InlineData("42")]
    public void Numeric_literals_are_single_tokens(string literal)
    {
        var token = Assert.Single(SqlTokenizer.Tokenize(literal, SqlDialect.SqlServer));
        Assert.Equal(SqlTokenKind.Number, token.Kind);
        Assert.Equal(literal, token.Text);
    }

    [Theory]
    [InlineData("?")]
    [InlineData("?12")]
    [InlineData("$name")]
    public void Sqlite_placeholders_are_parameters(string placeholder)
    {
        var token = Assert.Single(SqlTokenizer.Tokenize(placeholder, SqlDialect.Sqlite));
        Assert.Equal(SqlTokenKind.Parameter, token.Kind);
        Assert.Equal(placeholder, token.Text);
    }

    [Fact]
    public void Postgres_question_mark_stays_symbol()
    {
        var token = Assert.Single(SqlTokenizer.Tokenize("?", SqlDialect.Postgres));
        Assert.Equal(SqlTokenKind.Symbol, token.Kind);
    }

    [Theory]
    [InlineData("SELECT 'abc")]
    [InlineData("SELECT \"abc")]
    [InlineData("SELECT /* abc")]
    public void Unterminated_input_throws(string sql) =>
        Assert.Throws<SqlSyntaxException>(() => SqlTokenizer.Tokenize(sql, SqlDialect.Sqlite));
}
