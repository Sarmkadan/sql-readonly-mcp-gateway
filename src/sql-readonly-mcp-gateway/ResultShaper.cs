using System.Globalization;
using System.Text;

namespace SqlReadonlyMcpGateway;

public enum ResultFormat
{
    Markdown,
    Csv,
}

/// <summary>Rows returned by a query after policy filtering and masking.</summary>
public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool RowLimitHit, int MaxRows);

/// <summary>
/// Renders a <see cref="QueryResult"/> as markdown or CSV within an approximate token budget
/// (about four characters per token), appending a note whenever something was cut.
/// </summary>
public static class ResultShaper
{
    public const int MaxCellLength = 200;

    public static int EstimateTokens(string text) => (text.Length + 3) / 4;

    public static string Shape(QueryResult result, ResultFormat format, int tokenBudget)
    {
        var budgetChars = tokenBudget * 4;
        var sb = new StringBuilder();
        if (format == ResultFormat.Markdown)
        {
            sb.Append("| ").AppendJoin(" | ", result.Columns.Select(EscapeMarkdown)).AppendLine(" |");
            sb.Append('|').AppendJoin("", result.Columns.Select(_ => "---|")).AppendLine();
        }
        else
        {
            sb.AppendJoin(",", result.Columns.Select(EscapeCsv)).Append('\n');
        }

        var reserve = 200;
        var written = 0;
        foreach (var row in result.Rows)
        {
            var line = format == ResultFormat.Markdown
                ? "| " + string.Join(" | ", row.Select(v => EscapeMarkdown(Render(v)))) + " |\n"
                : string.Join(",", row.Select(v => EscapeCsv(Render(v)))) + "\n";
            if (sb.Length + line.Length + reserve > budgetChars)
            {
                break;
            }

            sb.Append(line);
            written++;
        }

        var notes = new List<string>();
        if (written < result.Rows.Count)
        {
            notes.Add($"output truncated to {written} of {result.Rows.Count} rows to fit the token budget of {tokenBudget}");
        }

        if (result.RowLimitHit)
        {
            notes.Add($"result capped at maxRows={result.MaxRows}; more rows exist");
        }

        if (result.Rows.Count == 0)
        {
            notes.Add("query returned no rows");
        }

        foreach (var note in notes)
        {
            sb.Append(format == ResultFormat.Markdown ? "\n> Note: " : "# note: ").Append(note).Append('\n');
        }

        return sb.ToString();
    }

    internal static string Render(object? value)
    {
        var text = value switch
        {
            null or DBNull => "NULL",
            byte[] bytes => $"<{bytes.Length} bytes>",
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        return text.Length > MaxCellLength ? string.Concat(text.AsSpan(0, MaxCellLength), "...") : text;
    }

    private static string EscapeMarkdown(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string EscapeCsv(string text)
    {
        var needsQuotes = text.AsSpan().IndexOfAny(",\"\n\r") >= 0;
        var escaped = text.Replace("\"", "\"\"", StringComparison.Ordinal);
        // Neutralise spreadsheet formula injection.
        if (escaped.Length > 0 && "=+-@".Contains(escaped[0], StringComparison.Ordinal) && !double.TryParse(escaped, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            escaped = "'" + escaped;
        }

        return needsQuotes ? "\"" + escaped + "\"" : escaped;
    }
}
