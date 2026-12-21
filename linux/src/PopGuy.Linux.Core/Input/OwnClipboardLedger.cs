namespace PopGuy.Linux.Core.Input;

/// <summary>
/// PopGuy's own clipboard writes that the Wayland helper has not reported yet. The helper's owner-change signal comes
/// after the write; <see cref="Expect"/> is called once ownership is taken, and the first signal after it is then the
/// write's own (<see cref="TryMatchSignal"/>), not a user copy. An entry older than <see cref="ExpiryMs"/> is dropped (a
/// write whose signal never came must not swallow the user's next copy) and at most <see cref="MaxPending"/> are kept.
/// Milliseconds of one monotonic clock. Not thread-safe.
/// </summary>
public sealed class OwnClipboardLedger
{
    public const long ExpiryMs = 750;
    public const int MaxPending = 4;

    private readonly Queue<long> _pending = new();

    public int Pending => _pending.Count;

    /// <summary>A write of PopGuy's own was made at <paramref name="nowMs"/>.</summary>
    public void Expect(long nowMs)
    {
        Trim(nowMs);
        _pending.Enqueue(nowMs);
        while (_pending.Count > MaxPending) _pending.Dequeue();
    }

    /// <summary>An owner-change signal came at <paramref name="nowMs"/>: whether it is a pending own write's.</summary>
    public bool TryMatchSignal(long nowMs)
    {
        Trim(nowMs);
        if (_pending.Count == 0) return false;
        _pending.Dequeue();
        return true;
    }

    public void Clear() => _pending.Clear();

    private void Trim(long nowMs)
    {
        while (_pending.Count > 0 && nowMs - _pending.Peek() > ExpiryMs) _pending.Dequeue();
    }
}
