namespace PopGuy.Linux.Core.Composer;

public enum ShellRcBlockStatus
{
    Absent,
    Present,
    /// <summary>A begin marker without an end marker after it.</summary>
    Unterminated,
}

/// <summary>
/// The marked block PopGuy keeps in a shell rc file (the macOS ShellSetup twin), as pure text edits: only the lines
/// from the begin marker to the end marker are ever added, replaced or deleted, every other line stays byte for byte.
/// Lines are split at "\n" only, so a CRLF file keeps its "\r". A begin marker without an end marker is refused
/// (<see cref="FormatException"/>), never guessed. Insert is idempotent.
/// </summary>
public static class ShellRcBlock
{
    public const string BeginMarker = "# >>> PopGuy Terminal Composer >>>";
    public const string EndMarker = "# <<< PopGuy Terminal Composer <<<";

    public static ShellRcBlockStatus Status(string text)
    {
        var lines = text.Split('\n');
        var begin = Array.FindIndex(lines, IsBegin);
        if (begin < 0) return ShellRcBlockStatus.Absent;
        return FindEnd(lines, begin) < 0 ? ShellRcBlockStatus.Unterminated : ShellRcBlockStatus.Present;
    }

    /// <summary>The lines between the markers (joined with "\n"); null when there is no complete block.</summary>
    public static string? Body(string text)
    {
        var lines = text.Split('\n');
        var begin = Array.FindIndex(lines, IsBegin);
        if (begin < 0) return null;
        var end = FindEnd(lines, begin);
        return end < 0 ? null : string.Join('\n', lines[(begin + 1)..end]);
    }

    /// <summary>Adds the block at the end (after a blank line), or replaces the existing one in place.</summary>
    public static string Insert(string text, string body)
    {
        var block = BeginMarker + "\n" + body + "\n" + EndMarker;
        var lines = text.Split('\n').ToList();
        if (Locate(lines) is { } range)
        {
            lines.RemoveRange(range.Begin, range.End - range.Begin + 1);
            lines.InsertRange(range.Begin, block.Split('\n'));
            return string.Join('\n', lines);
        }
        var updated = text;
        if (updated.Length > 0)
        {
            if (!updated.EndsWith('\n')) updated += "\n";
            if (!updated.EndsWith("\n\n", StringComparison.Ordinal)) updated += "\n";
        }
        return updated + block + "\n";
    }

    /// <summary>Deletes the block and the blank line before it; the text is unchanged when there is no block.</summary>
    public static string Remove(string text)
    {
        var lines = text.Split('\n').ToList();
        if (Locate(lines) is not { } range) return text;
        lines.RemoveRange(range.Begin, range.End - range.Begin + 1);
        if (range.Begin > 0 && string.IsNullOrWhiteSpace(lines[range.Begin - 1])) lines.RemoveAt(range.Begin - 1);
        return string.Join('\n', lines);
    }

    private static (int Begin, int End)? Locate(List<string> lines)
    {
        var begin = lines.FindIndex(IsBegin);
        if (begin < 0) return null;
        var end = FindEnd(lines, begin);
        return end < 0 ? throw new FormatException("The PopGuy start marker has no end marker.") : (begin, end);
    }

    private static int FindEnd(IList<string> lines, int begin)
    {
        for (var i = begin + 1; i < lines.Count; i++)
            if (lines[i].Trim() == EndMarker) return i;
        return -1;
    }

    private static bool IsBegin(string line) => line.Trim() == BeginMarker;
}
