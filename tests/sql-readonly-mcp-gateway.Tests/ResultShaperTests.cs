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
    public void Markdown_escapes_pipes_and_newlines_and_clips_long_cells()
    {
        var result = new QueryResult(["v"], [["a|b\nc"], [new string('z', 500)]], false, 10);
        var text = ResultShaper.Shape(result, ResultFormat.Markdown, 2000);
        Assert.Contains("a\\|b c", text);
        Assert.Contains(new string('z', ResultShaper.MaxCellLength) + "...", text);
        Assert.DoesNotContain(new string('z', ResultShaper.MaxCellLength + 1), text);
    }

    [Fact]
    public void Empty_and_capped_results_are_annotated()
    {
        Assert.Contains("no rows", ResultShaper.Shape(Rows(0), ResultFormat.Markdown, 500));
        Assert.Contains("maxRows=50", ResultShaper.Shape(Rows(3, limitHit: true), ResultFormat.Csv, 500));
    }
}
