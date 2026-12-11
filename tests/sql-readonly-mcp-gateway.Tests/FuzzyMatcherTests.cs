using System.Diagnostics;

namespace SqlReadonlyMcpGateway.Tests;

public class FuzzyMatcherTests
{
    private static ColumnInfo Col(string table, string column, string? comment = null) =>
        new("main", table, column, "TEXT", comment);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    [InlineData("_-.")]
    public void Empty_whitespace_or_punctuation_query_returns_no_matches(string query)
    {
        var columns = new[] { Col("users", "email"), Col("users", "id") };
        Assert.Empty(FuzzyMatcher.Find(columns, query, minScore: 0.0));
    }

    [Fact]
    public void Camel_case_and_snake_case_columns_match_spaced_query_with_equal_score()
    {
        var columns = new[] { Col("events", "createdAt"), Col("events", "created_at") };

        var matches = FuzzyMatcher.Find(columns, "created at");

        Assert.Equal(2, matches.Count);
        Assert.Equal(["createdAt", "created_at"], matches.Select(m => m.Column.Column).OrderBy(c => c, StringComparer.Ordinal));
        Assert.Equal(matches[0].Score, matches[1].Score);
        Assert.Equal(1.0, matches[0].Score);
    }

    [Fact]
    public void Normalize_splits_only_lower_to_upper_boundaries_and_treats_punctuation_as_separator()
    {
        Assert.Equal("httpserver", FuzzyMatcher.Normalize("HTTPServer"));
        Assert.Equal("order id", FuzzyMatcher.Normalize("order-id"));
    }

    [Fact]
    public void Transposed_typo_still_matches_above_min_score()
    {
        var columns = new[] { Col("users", "email"), Col("users", "phone") };

        var matches = FuzzyMatcher.Find(columns, "emial");

        var top = Assert.Single(matches, m => m.Column.Column == "email");
        Assert.True(top.Score >= 0.45, $"Score was {top.Score}");
        Assert.Equal("email", matches[0].Column.Column);
    }

    [Fact]
    public void Limit_is_honoured_and_equal_scores_are_ordered_by_table_then_column_case_insensitively()
    {
        var columns = new[]
        {
            Col("Beta", "name"),
            Col("alpha", "name"),
            Col("Gamma", "name"),
            Col("delta", "name"),
        };

        var all = FuzzyMatcher.Find(columns, "name");
        Assert.Equal(["alpha", "Beta", "delta", "Gamma"], all.Select(m => m.Column.Table));
        Assert.All(all, m => Assert.Equal(1.0, m.Score));

        var limited = FuzzyMatcher.Find(columns, "name", limit: 2);
        Assert.Equal(["alpha", "Beta"], limited.Select(m => m.Column.Table));
    }

    [Fact]
    public void Min_score_of_one_returns_only_exact_matches()
    {
        var columns = new[]
        {
            Col("users", "email"),
            Col("users", "email_verified_at"),
            Col("users", "emails"),
        };

        var matches = FuzzyMatcher.Find(columns, "email", minScore: 1.0);

        Assert.Equal(["email"], matches.Select(m => m.Column.Column));
    }

    [Fact]
    public void Comment_only_match_scores_at_most_point_eight()
    {
        var columns = new[] { Col("orders", "total", "Gross amount in euro") };

        var match = Assert.Single(FuzzyMatcher.Find(columns, "amount", minScore: 0.0));

        Assert.True(match.Score <= 0.8, $"Score was {match.Score}");
        Assert.Equal(0.8 * 0.85, match.Score);
    }

    [Fact]
    public void Non_ascii_queries_do_not_throw_and_match_non_ascii_column_names()
    {
        var columns = new[]
        {
            Col("items", "订单"),
            Col("items", "Ünïcode"),
            Col("items", "straße"),
        };

        Assert.Equal("straße", FuzzyMatcher.Normalize("straße"));
        Assert.Equal("ünïcode", FuzzyMatcher.Normalize("Ünïcode"));

        foreach (var query in new[] { "straße", "Ünïcode", "订单" })
        {
            var exception = Record.Exception(() => FuzzyMatcher.Find(columns, query, minScore: 0.0));
            Assert.Null(exception);
        }

        var matches = FuzzyMatcher.Find(columns, "订单");
        Assert.Equal("订单", matches[0].Column.Column);
        Assert.Equal(1.0, matches[0].Score);
    }

    [Fact]
    public void Levenshtein_is_fast_on_long_strings_and_handles_substitution_and_transposition()
    {
        var identical = new string('a', 4000);
        var substituted = identical[..2000] + "b" + identical[2001..];
        var transposed = new string('a', 2000) + "bc" + new string('a', 1998);
        var swapped = new string('a', 2000) + "cb" + new string('a', 1998);

        var same = Timed(() => FuzzyMatcher.Levenshtein(identical, identical), out var sameElapsed);
        var oneSubstitution = Timed(() => FuzzyMatcher.Levenshtein(identical, substituted), out var substitutionElapsed);
        var oneTransposition = Timed(() => FuzzyMatcher.Levenshtein(transposed, swapped), out var transpositionElapsed);

        Assert.Equal(0, same);
        Assert.Equal(1, oneSubstitution);
        Assert.Equal(1, oneTransposition);
        Assert.True(sameElapsed < TimeSpan.FromSeconds(2), $"Identical pair took {sameElapsed}");
        Assert.True(substitutionElapsed < TimeSpan.FromSeconds(2), $"Substitution pair took {substitutionElapsed}");
        Assert.True(transpositionElapsed < TimeSpan.FromSeconds(2), $"Transposition pair took {transpositionElapsed}");
    }

    private static int Timed(Func<int> action, out TimeSpan elapsed)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = action();
        stopwatch.Stop();
        elapsed = stopwatch.Elapsed;
        return result;
    }
}
