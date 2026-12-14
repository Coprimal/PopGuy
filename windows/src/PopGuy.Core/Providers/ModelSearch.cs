namespace PopGuy.Core.Providers;

/// <summary>
/// Filters a "Load models" list by the text typed in the Settings model picker's search box (macOS ModelSearch.swift):
/// fuzzy, case-insensitive and ranked. Every whitespace-separated word of the query must match the id. A word found
/// whole in the id ranks above one whose letters are only scattered through it (fzf style), a whole word that starts
/// or ends at a segment edge ("/", "-", ".", ":", "_") ranks higher still. Ties go to the shorter id ("gpt-4o" before
/// "gpt-4o-mini"), then keep the list's order. Pure.
/// </summary>
public static class ModelSearch
{
    private const int Exact = 1000;
    private const int Substring = 300;
    private const int StartsSegment = 100;
    private const int EndsSegment = 50;
    private const int Scattered = 100;
    private const int Consecutive = 5;
    private const int Boundary = 10;

    private static readonly char[] Separators = ['/', '-', '.', ':', '_', ' ', '@'];

    /// <summary>The ids matching <paramref name="query"/>, best first; a blank query returns <paramref name="models"/>.</summary>
    public static IReadOnlyList<string> Filter(IReadOnlyList<string> models, string query)
    {
        var words = query.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return models;
        var hits = new List<(int Index, int Score, int Length)>();
        for (var index = 0; index < models.Count; index++)
        {
            var id = models[index].ToLowerInvariant();
            var total = 0;
            var matched = true;
            foreach (var word in words)
            {
                if (Score(word, id) is not { } score)
                {
                    matched = false;
                    break;
                }
                total += score;
            }
            if (matched)
                hits.Add((index, total, id.Length));
        }
        hits.Sort((a, b) =>
            a.Score != b.Score ? b.Score.CompareTo(a.Score)
            : a.Length != b.Length ? a.Length.CompareTo(b.Length)
            : a.Index.CompareTo(b.Index));
        return [.. hits.Select(hit => models[hit.Index])];
    }

    /// <summary>The best score of <paramref name="word"/> in <paramref name="id"/>, or null when its letters do not all appear in order.</summary>
    private static int? Score(string word, string id)
    {
        int n = word.Length, m = id.Length;
        if (n == 0 || n > m)
            return null;
        if (word == id)
            return Exact;

        int? best = null;
        for (var start = id.IndexOf(word, StringComparison.Ordinal); start >= 0;
             start = start + 1 < m ? id.IndexOf(word, start + 1, StringComparison.Ordinal) : -1)
        {
            var score = Substring;
            if (StartsBoundary(id, start)) score += StartsSegment;
            if (start + n == m || Separators.Contains(id[start + n])) score += EndsSegment;
            best = Math.Max(best ?? score, score);
        }
        if (best is not null)
            return best;

        for (var start = 0; start < m; start++)
        {
            if (id[start] != word[0])
                continue;
            // A later start cannot match when this one runs out of letters.
            if (ScatteredScore(word, id, start) is not { } score)
                break;
            best = Math.Max(best ?? score, score);
        }
        // A scattered match never outranks a whole one.
        return best is { } value ? Math.Min(value, Substring - 1) : null;
    }

    /// <summary>Greedy in-order match from <paramref name="start"/>: bonuses for adjacent letters and segment starts, one point off per skipped character.</summary>
    private static int? ScatteredScore(string word, string id, int start)
    {
        var score = Scattered;
        var position = start;
        int? previous = null;
        foreach (var character in word)
        {
            while (position < id.Length && id[position] != character) position++;
            if (position >= id.Length)
                return null;
            if (previous is { } last)
                score += position == last + 1 ? Consecutive : -(position - last - 1);
            if (StartsBoundary(id, position)) score += Boundary;
            previous = position;
            position++;
        }
        return score;
    }

    private static bool StartsBoundary(string id, int index) => index == 0 || Separators.Contains(id[index - 1]);
}
