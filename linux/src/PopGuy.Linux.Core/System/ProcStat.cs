namespace PopGuy.Linux.Core.SystemServices;

/// <summary>The fields of /proc/&lt;pid&gt;/stat that process tracking needs.</summary>
/// <param name="Ppid">Field 4, the parent pid.</param>
/// <param name="Pgrp">Field 5, the process group id.</param>
/// <param name="StartTime">Field 22, the start time in clock ticks after boot: with the pid it identifies one process, so a reused pid differs.</param>
public readonly record struct ProcStat(int Ppid, int Pgrp, ulong StartTime)
{
    /// <summary>
    /// Parses the content of /proc/&lt;pid&gt;/stat. The comm field (2) is in parentheses and may hold spaces and
    /// parentheses itself, so the fields after it start after the last ")". Null when the content is malformed.
    /// </summary>
    public static ProcStat? Parse(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        var close = content.LastIndexOf(')');
        if (close < 0) return null;
        // Index 0 is field 3 (state); field n is at n - 3.
        var fields = content[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length < 20) return null;
        return int.TryParse(fields[1], out var ppid) && int.TryParse(fields[2], out var pgrp) && ulong.TryParse(fields[19], out var start)
            ? new ProcStat(ppid, pgrp, start)
            : null;
    }
}
