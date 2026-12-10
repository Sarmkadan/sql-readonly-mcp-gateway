namespace SqlReadonlyMcpGateway;

public sealed record ColumnMatch(ColumnInfo Column, double Score);

/// <summary>
/// Ranks columns against a search term using exact, substring, token-overlap and edit-distance signals
/// over table names, column names and comments.
/// </summary>
public static class FuzzyMatcher
{
    public static IReadOnlyList<ColumnMatch> Find(IEnumerable<ColumnInfo> columns, string query, int limit = 20, double minScore = 0.45)
    {
        var q = Normalize(query);
        if (q.Length == 0)
        {
            return [];
        }

        return columns
            .Select(c => new ColumnMatch(c, Score(c, q)))
            .Where(m => m.Score >= minScore)
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Column.Table, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Column.Column, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    internal static double Score(ColumnInfo column, string normalizedQuery)
    {
        var name = Normalize(column.Column);
        var best = ScoreText(name, normalizedQuery);
        best = Math.Max(best, 0.9 * ScoreText(Normalize(column.Table + " " + column.Column), normalizedQuery));
        if (!string.IsNullOrWhiteSpace(column.Comment))
        {
            best = Math.Max(best, 0.8 * ScoreText(Normalize(column.Comment), normalizedQuery));
        }

        return best;
    }

    private static double ScoreText(string text, string query)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        if (text == query)
        {
            return 1.0;
        }

        if (text.Contains(query, StringComparison.Ordinal))
        {
            return 0.85;
        }

        var textTokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var queryTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var overlap = queryTokens.Count(qt => textTokens.Any(tt => tt.StartsWith(qt, StringComparison.Ordinal) || Similarity(tt, qt) >= 0.75));
        var tokenScore = 0.75 * overlap / queryTokens.Length;
        return Math.Max(tokenScore, 0.7 * Similarity(text, query));
    }

    internal static double Similarity(string a, string b)
    {
        var max = Math.Max(a.Length, b.Length);
        return max == 0 ? 1 : 1.0 - (double)Levenshtein(a, b) / max;
    }

    /// <summary>Optimal string alignment distance: Levenshtein plus adjacent transpositions.</summary>
    internal static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            d[i, 0] = i;
        }

        for (var j = 0; j <= b.Length; j++)
        {
            d[0, j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }

    /// <summary>Lower-cases and splits snake_case and camelCase into space-separated words.</summary>
    internal static string Normalize(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsUpper(c) && i > 0 && char.IsLower(text[i - 1]))
            {
                sb.Append(' ');
            }

            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
