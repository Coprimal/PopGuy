namespace PopGuy.Linux.Core.Capture;

/// <summary>Parses /proc/&lt;pid&gt;/task/&lt;tid&gt;/children (space-separated pids). Pure.</summary>
public static class ProcChildren
{
    /// <summary>The valid pids in <paramref name="content"/>, at most <paramref name="max"/>; junk tokens are skipped.</summary>
    public static IReadOnlyList<uint> Parse(string? content, int max)
    {
        var pids = new List<uint>();
        if (string.IsNullOrWhiteSpace(content) || max <= 0) return pids;
        foreach (var token in content.Split([' ', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!uint.TryParse(token, out var pid) || pid == 0) continue;
            pids.Add(pid);
            if (pids.Count >= max) break;
        }
        return pids;
    }

    /// <summary>
    /// Whether any descendant of <paramref name="root"/> satisfies <paramref name="matches"/>, searched breadth first to
    /// <paramref name="maxDepth"/> generations (a shell under a wrapper or multiplexer), at most <paramref name="maxPerLevel"/>
    /// processes per generation and <paramref name="maxTotal"/> in all; the bounds make the search cheap and finite against
    /// a fork bomb. <paramref name="readChildren"/> returns a pid's children as /proc lists them (null on any failure).
    /// The root itself never matches.
    /// </summary>
    public static bool HasDescendant(
        uint root, Func<uint, string?> readChildren, Func<uint, bool> matches, int maxDepth, int maxPerLevel, int maxTotal)
    {
        var level = new List<uint> { root };
        var seen = new HashSet<uint> { root };
        var total = 0;
        for (var depth = 0; depth < maxDepth && level.Count > 0 && total < maxTotal; depth++)
        {
            var next = new List<uint>();
            foreach (var parent in level)
            {
                if (total >= maxTotal) break;
                foreach (var child in Parse(readChildren(parent), Math.Min(maxPerLevel - next.Count, maxTotal - total)))
                {
                    if (!seen.Add(child)) continue;
                    total++;
                    if (matches(child)) return true;
                    next.Add(child);
                }
                if (next.Count >= maxPerLevel) break;
            }
            level = next;
        }
        return false;
    }
}

