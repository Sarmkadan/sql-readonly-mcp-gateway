using System.Collections;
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

    private const int MaxArrayDepth = 3;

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
        var sb = new StringBuilder();
        AppendValue(sb, value, 0);
        return Clip(sb.ToString());
    }

    private static void AppendValue(StringBuilder sb, object? value, int depth)
    {
        switch (value)
        {
            case null or DBNull:
                sb.Append("NULL");
                break;
            case string s:
                sb.Append(s);
                break;
            case byte[] bytes:
                sb.Append(bytes.Length is >= 1 and <= 32 ? "0x" + Convert.ToHexString(bytes) : $"<{bytes.Length} bytes>");
                break;
            case BlobCell blob:
                sb.Append(CultureInfo.InvariantCulture, $"<{blob.Length} bytes>");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case DateTime dt:
                sb.Append(dt.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset dto:
                sb.Append(dto.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateOnly date:
                sb.Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case TimeOnly time:
                sb.Append(FormatTimeOnly(time));
                break;
            case TimeSpan span:
                sb.Append(span.ToString("c", CultureInfo.InvariantCulture));
                break;
            case Guid guid:
                sb.Append(guid.ToString("D", CultureInfo.InvariantCulture));
                break;
            case IFormattable f:
                sb.Append(f.ToString(null, CultureInfo.InvariantCulture));
                break;
            case IEnumerable items:
                AppendCollection(sb, items, depth);
                break;
            default:
                sb.Append(value.ToString() ?? "");
                break;
        }
    }

    private static void AppendCollection(StringBuilder sb, IEnumerable items, int depth)
    {
        if (depth >= MaxArrayDepth)
        {
            sb.Append("[...]");
            return;
        }

        sb.Append('[');
        var first = true;
        foreach (var item in items)
        {
            // Stop once the cell is already over the clip length so huge or endless sources are not fully enumerated.
            if (sb.Length > MaxCellLength)
            {
                break;
            }

            if (!first)
            {
                sb.Append(", ");
            }

            first = false;
            AppendValue(sb, item, depth + 1);
        }

        sb.Append(']');
    }

    private static string FormatTimeOnly(TimeOnly time)
    {
        var text = time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        return text.EndsWith('.') ? text[..^1] : text;
    }

    private static string Clip(string text)
    {
        if (text.Length <= MaxCellLength)
        {
            return text;
        }

        var cut = MaxCellLength;
        // Do not keep a high surrogate whose low half would be cut off.
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "...");
    }

    private static string EscapeMarkdown(string text)
    {
        // A backslash is escaped first so that a stored backslash cannot cancel the escape of a following pipe.
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            string? replacement = c switch
            {
                '\\' => "\\\\",
                '|' => "\\|",
                '\r' => string.Empty,
                '\u2028' or '\u2029' => " ",
                _ => char.IsControl(c) ? " " : null,
            };
            if (replacement is null)
            {
                sb?.Append(c);
                continue;
            }

            sb ??= new StringBuilder(text.Length + 8).Append(text, 0, i);
            sb.Append(replacement);
        }

        return sb is null ? text : sb.ToString();
    }

    private static string EscapeCsv(string text)
    {
        var needsQuotes = text.AsSpan().IndexOfAny(",\"\n\r\t") >= 0 || text.StartsWith(' ') || text.EndsWith(' ');
        var escaped = text.Replace("\"", "\"\"", StringComparison.Ordinal);

        // Neutralise spreadsheet formula injection. Spreadsheets still evaluate a formula preceded by
        // whitespace or control characters, so the check looks at the first character after them.
        var start = 0;
        while (start < text.Length && IsBlank(text[start]))
        {
            start++;
        }

        var end = text.Length;
        while (end > start && IsBlank(text[end - 1]))
        {
            end--;
        }

        var formula = start < text.Length
            && "=+-@".Contains(text[start], StringComparison.Ordinal)
            && !double.TryParse(text.AsSpan(start, end - start), NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        var leadingTabOrCr = text.Length > 0 && (text[0] == '\t' || text[0] == '\r');
        if (formula || leadingTabOrCr)
        {
            escaped = "'" + escaped;
        }

        return needsQuotes ? "\"" + escaped + "\"" : escaped;
    }

    private static bool IsBlank(char c) => char.IsWhiteSpace(c) || char.IsControl(c);
}
