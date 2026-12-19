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
}
