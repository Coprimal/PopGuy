namespace PopGuy.Linux.Core.Shell;

/// <summary>
/// Splits the byte stream of the shell helper socket into newline-terminated lines. A line longer than
/// <see cref="ShellHelperContract.MaxLineBytes"/> (newline excluded) is dropped entirely, up to its newline, and
/// framing resumes with the next line; <see cref="DroppedLines"/> counts them. Memory is bounded by the cap: an
/// oversize line is never buffered past it. Empty lines are skipped. A CR before the newline stays in the line (the
/// decoders do not accept it as part of a key name). Not thread safe: one reader loop owns it.
/// </summary>
public sealed class ShellLineFramer
{
    private readonly int _max;
    private readonly List<byte> _buffer = [];
    private bool _dropping;

    /// <summary>A framer with the contract's cap (a smaller <paramref name="maxLineBytes"/> is for tests).</summary>
    public ShellLineFramer(int maxLineBytes = ShellHelperContract.MaxLineBytes) => _max = maxLineBytes;

    /// <summary>How many oversize lines were dropped so far.</summary>
    public int DroppedLines { get; private set; }

    /// <summary>The bytes of the current partial line held back (never more than the cap).</summary>
    public int BufferedBytes => _buffer.Count;

    /// <summary>Feeds the next chunk; returns the complete lines it finished, without their newline.</summary>
    public IReadOnlyList<byte[]> Push(ReadOnlySpan<byte> chunk)
    {
        var lines = new List<byte[]>();
        while (!chunk.IsEmpty)
        {
            var nl = chunk.IndexOf((byte)'\n');
            var part = nl < 0 ? chunk : chunk[..nl];
            if (!_dropping)
            {
                if (_buffer.Count + part.Length > _max)
                {
                    _dropping = true;
                    _buffer.Clear();
                    DroppedLines++;
                }
                else
                {
                    _buffer.AddRange(part.ToArray());
                }
            }
            if (nl < 0) break;
            if (!_dropping && _buffer.Count > 0) lines.Add([.. _buffer]);
            _buffer.Clear();
            _dropping = false;
            chunk = chunk[(nl + 1)..];
        }
        return lines;
    }
}
