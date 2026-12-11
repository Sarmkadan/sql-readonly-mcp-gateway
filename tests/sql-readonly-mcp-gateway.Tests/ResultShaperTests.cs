using System.Globalization;

namespace SqlReadonlyMcpGateway.Tests;

public class ResultShaperTests
{
    private static QueryResult Rows(int count, bool limitHit = false) =>
        new(["id", "note"], Enumerable.Range(1, count).Select(i => new object?[] { i, "row " + i }).ToList(), limitHit, 50);

    [Fact]
    public void Markdown_has_header_separator_and_rows()
    {
        var text = ResultShaper.Shape(Rows(2), ResultFormat.Markdown, 1000);
        Assert.StartsWith("| id | note |\n|---|---|\n| 1 | row 1 |\n| 2 | row 2 |\n", text);
        Assert.DoesNotContain("Note:", text);
    }

    [Fact]
    public void Token_budget_truncates_with_note()
    {
        var text = ResultShaper.Shape(Rows(500), ResultFormat.Markdown, 200);
        Assert.True(ResultShaper.EstimateTokens(text) <= 200);
        Assert.Contains("output truncated to", text);
        Assert.Contains("of 500 rows", text);
    }

    [Fact]
    public void Csv_quotes_and_neutralises_formulas()
    {
        var result = new QueryResult(["a", "b"], [["x,y", "=HYPERLINK(\"evil\")"], [null, -5]], false, 10);
        var text = ResultShaper.Shape(result, ResultFormat.Csv, 1000);
        Assert.Contains("\"x,y\",\"'=HYPERLINK(\"\"evil\"\")\"", text);
        Assert.Contains("NULL,-5", text);
    }

    [Fact]
    public void Csv_neutralises_tab_and_space_prefixed_formulas()
    {
        var result = new QueryResult(["v"], [["\t=1+1"], ["  =cmd|' /C calc'!A0"], ["\r=2"], ["@SUM(A1)"], ["-5 apples"]], false, 10);
        var text = ResultShaper.Shape(result, ResultFormat.Csv, 1000);
        var expected = "v\n"
            + "\"'\t=1+1\"\n"
            + "\"'  =cmd|' /C calc'!A0\"\n"
            + "\"'\r=2\"\n"
            + "'@SUM(A1)\n"
            + "'-5 apples\n";
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Csv_keeps_plain_numbers()
    {
        var result = new QueryResult(["v"], [["-5"], ["+1.5e3"], ["-0.25"], [" -5"]], false, 10);
        var text = ResultShaper.Shape(result, ResultFormat.Csv, 1000);
        Assert.Equal("v\n-5\n+1.5e3\n-0.25\n\" -5\"\n", text);
    }

    [Fact]
    public void Markdown_escapes_pipes_and_newlines_and_clips_long_cells()
    {
        var result = new QueryResult(["v"], [["a|b\nc"], [new string('z', 500)]], false, 10);
        var text = ResultShaper.Shape(result, ResultFormat.Markdown, 2000);
        Assert.Contains("a\\|b c", text);
        Assert.Contains(new string('z', ResultShaper.MaxCellLength) + "...", text);
        Assert.DoesNotContain(new string('z', ResultShaper.MaxCellLength + 1), text);
    }

    [Fact]
    public void Markdown_escapes_backslash_before_pipe()
    {
        var text = ResultShaper.Shape(new QueryResult(["v"], [[@"\|"]], false, 10), ResultFormat.Markdown, 1000);
        Assert.Contains(@"| \\\| |" + "\n", text);
    }

    [Fact]
    public void Markdown_replaces_control_and_line_separator_characters()
    {
        var text = ResultShaper.Shape(new QueryResult(["v"], [["a\tb\u2028c\u0001d"]], false, 10), ResultFormat.Markdown, 1000);
        Assert.Contains("| a b c d |\n", text);
    }

    [Fact]
    public void Markdown_header_names_are_escaped_too()
    {
        var text = ResultShaper.Shape(new QueryResult(["a|b"], [["x"]], false, 10), ResultFormat.Markdown, 1000);
        Assert.StartsWith("| a\\|b |\n", text);
    }

    [Fact]
    public void Empty_and_capped_results_are_annotated()
    {
        Assert.Contains("no rows", ResultShaper.Shape(Rows(0), ResultFormat.Markdown, 500));
        Assert.Contains("maxRows=50", ResultShaper.Shape(Rows(3, limitHit: true), ResultFormat.Csv, 500));
    }

    [Fact]
    public void Arrays_and_lists_render_elements()
    {
        Assert.Equal("[1, 2, 3]", ResultShaper.Render(new[] { 1, 2, 3 }));
        Assert.Equal("[a, NULL, b]", ResultShaper.Render(new[] { "a", null, "b" }));
        Assert.Equal("[1.5, 2]", ResultShaper.Render(new List<double> { 1.5, 2 }));
    }

    [Fact]
    public void Bool_renders_as_sql_literal()
    {
        Assert.Equal("true", ResultShaper.Render(true));
        Assert.Equal("false", ResultShaper.Render(false));
    }

    [Fact]
    public void Temporal_values_render_unambiguously()
    {
        Assert.Equal("2026-01-31T10:00:00.0000000+00:00", ResultShaper.Render(new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero)));
        Assert.Equal("2026-01-31", ResultShaper.Render(new DateOnly(2026, 1, 31)));
        Assert.Equal("09:05:00", ResultShaper.Render(new TimeOnly(9, 5, 0)));
        Assert.Equal("01:30:00", ResultShaper.Render(TimeSpan.FromMinutes(90)));
    }

    [Fact]
    public void Guid_and_small_binary_render_as_keys()
    {
        var guid = Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301");
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", ResultShaper.Render(guid));
        Assert.Equal("0xDEAD", ResultShaper.Render(new byte[] { 0xDE, 0xAD }));
        Assert.Equal("<64 bytes>", ResultShaper.Render(new byte[64]));
        Assert.Equal("<0 bytes>", ResultShaper.Render(Array.Empty<byte>()));
    }

    [Fact]
    public void Decimal_ignores_current_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1234.5", ResultShaper.Render(1234.5m));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Clip_does_not_split_surrogate_pairs()
    {
        var text = new string('a', 199) + string.Concat(Enumerable.Repeat("\U0001F600", 10));

        var rendered = ResultShaper.Render(text);

        Assert.EndsWith("...", rendered);
        Assert.True(rendered.Length <= ResultShaper.MaxCellLength + 3);
        for (var i = 0; i < rendered.Length; i++)
        {
            if (char.IsHighSurrogate(rendered[i]))
            {
                Assert.True(i + 1 < rendered.Length && char.IsLowSurrogate(rendered[i + 1]), $"unpaired high surrogate at {i}");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(rendered[i]), $"unpaired low surrogate at {i}");
            }
        }
    }

    [Fact]
    public void Huge_array_is_clipped_without_full_enumeration()
    {
        var rendered = ResultShaper.Render(Exploding());

        Assert.EndsWith("...", rendered);
    }

    private static IEnumerable<int> Exploding()
    {
        for (var i = 0; i < 1000; i++)
        {
            yield return i;
        }

        throw new InvalidOperationException("enumerated past the cap");
    }
}
