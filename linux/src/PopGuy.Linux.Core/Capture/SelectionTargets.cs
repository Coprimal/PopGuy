namespace PopGuy.Linux.Core.Capture;

/// <summary>
/// Policy for snapshotting an X11 selection (CLIPBOARD or PRIMARY): which offered targets to keep and how much data
/// to accept. Target names and sizes come from other clients and are untrusted. Pure; the X11 reader applies it.
/// </summary>
public static class SelectionTargets
{
    /// <summary>Longest target (atom) name accepted.</summary>
    public const int MaxNameLength = 256;

    /// <summary>Total bytes a snapshot may hold across all targets (64 MiB).</summary>
    public const long MaxTotalBytes = 64L * 1024 * 1024;

    /// <summary>Bytes a single target may hold (32 MiB).</summary>
    public const long MaxTargetBytes = 32L * 1024 * 1024;

    /// <summary>Chunk size to request and to expect in an INCR transfer (256 KiB).</summary>
    public const int IncrChunkBytes = 256 * 1024;

    // Protocol-meta targets (ICCCM and common extensions): they describe or drive a transfer, they are not content.
    // Exact, case-sensitive match: X atoms are case-sensitive.
    private static readonly HashSet<string> Meta = new(StringComparer.Ordinal)
    {
        "TARGETS", "TIMESTAMP", "MULTIPLE", "SAVE_TARGETS", "DELETE", "INSERT_SELECTION", "INSERT_PROPERTY",
        "LENGTH", "LIST_LENGTH", "INCR", "ATOM", "ATOM_PAIR", "NULL", "CLIENT_WINDOW", "HOST_NAME", "IP_ADDRESS",
        "OWNER_OS", "USER", "NAME", "PROCESS", "TASK", "CLASS", "CHARACTER_POSITION", "LINE_NUMBER", "COLUMN_NUMBER",
        "ODIF", "SPAN", "BACKGROUND", "FOREGROUND", "COMPOUND_TEXT_ATOM",
    };

    /// <summary>True for a protocol-meta target that must never be stored in a snapshot.</summary>
    public static bool IsMetaTarget(string name) => Meta.Contains(name);

    /// <summary>True when the name is non-empty, at most <see cref="MaxNameLength"/> chars and free of control chars.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength) return false;
        foreach (var c in name)
            if (char.IsControl(c)) return false;
        return true;
    }

    /// <summary>Keeps the content targets of a TARGETS reply: valid names, no meta targets, no duplicates, offered order.</summary>
    public static IReadOnlyList<string> Filter(IEnumerable<string>? offered)
    {
        var result = new List<string>();
        if (offered is null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in offered)
            if (IsValidName(name) && !IsMetaTarget(name) && seen.Add(name))
                result.Add(name);
        return result;
    }

    /// <summary>
    /// Like <see cref="Filter"/> for targets whose sizes are known: also refuses a negative size, a target over
    /// <see cref="MaxTargetBytes"/>, and any target that would take the snapshot past <see cref="MaxTotalBytes"/>.
    /// A refused target does not stop later, smaller ones from being kept.
    /// </summary>
    public static IReadOnlyList<string> SelectWithinCap(IEnumerable<(string Name, long Size)>? targets)
    {
        var result = new List<string>();
        if (targets is null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var (name, size) in targets)
        {
            if (!IsValidName(name) || IsMetaTarget(name) || seen.Contains(name)) continue;
            if (size < 0 || size > MaxTargetBytes || size > MaxTotalBytes - total) continue;
            seen.Add(name);
            total += size;
            result.Add(name);
        }
        return result;
    }

    /// <summary>Number of chunks of at most <paramref name="chunkBytes"/> needed for <paramref name="totalBytes"/>.</summary>
    public static int ChunkCount(long totalBytes, int chunkBytes)
    {
        if (totalBytes <= 0 || chunkBytes <= 0) return 0;
        return (int)((totalBytes + chunkBytes - 1) / chunkBytes);
    }
}

/// <summary>Outcome of feeding one chunk to an <see cref="IncrAccumulator"/>.</summary>
public enum IncrStatus
{
    /// <summary>The chunk was stored; wait for the next one.</summary>
    NeedMore,
    /// <summary>The zero-length terminator arrived; the data is complete.</summary>
    Complete,
    /// <summary>The cap was exceeded; the transfer must be abandoned.</summary>
    TooLarge,
}

/// <summary>
/// Accumulates the chunks of an INCR (incremental) selection transfer. A zero-length chunk ends the transfer. Never
/// grows past its cap: the chunk that would exceed it is dropped and the accumulator stays failed.
/// </summary>
public sealed class IncrAccumulator
{
    private readonly MemoryStream _data = new();

    /// <param name="maxBytes">Largest total accepted; defaults to <see cref="SelectionTargets.MaxTargetBytes"/>.</param>
    public IncrAccumulator(long maxBytes = SelectionTargets.MaxTargetBytes) => MaxBytes = maxBytes;

    /// <summary>The cap in bytes.</summary>
    public long MaxBytes { get; }

    /// <summary>Bytes stored so far.</summary>
    public long Length => _data.Length;

    /// <summary>True once the zero-length terminator was seen.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>True once a chunk was refused for exceeding the cap.</summary>
    public bool IsFailed { get; private set; }

    /// <summary>Adds a chunk. An empty chunk completes the transfer. Terminal states are sticky.</summary>
    public IncrStatus Append(ReadOnlySpan<byte> chunk)
    {
        if (IsFailed) return IncrStatus.TooLarge;
        if (IsComplete) return IncrStatus.Complete;
        if (chunk.IsEmpty)
        {
            IsComplete = true;
            return IncrStatus.Complete;
        }
        if (chunk.Length > MaxBytes - _data.Length)
        {
            IsFailed = true;
            return IncrStatus.TooLarge;
        }
        _data.Write(chunk);
        return IncrStatus.NeedMore;
    }

    /// <summary>The assembled data. Only valid once complete.</summary>
    public byte[] ToArray() =>
        IsComplete ? _data.ToArray() : throw new InvalidOperationException("INCR transfer is not complete.");
}
