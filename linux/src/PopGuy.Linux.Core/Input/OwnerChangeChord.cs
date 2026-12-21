namespace PopGuy.Linux.Core.Input;

/// <summary>What <see cref="OwnerChangeChord.OnOwnerChange"/> saw.</summary>
/// <param name="Fired">The change completed the chord.</param>
/// <param name="ArmingSequence">When fired: the clipboard sequence the first change carried; null when it had none.</param>
/// <param name="SecondSequence">When fired: the clipboard sequence the second change carried; null when it had none.</param>
public readonly record struct OwnerChangeStep(bool Fired, uint? ArmingSequence, uint? SecondSequence)
{
    public static OwnerChangeStep None => default;
}

/// <summary>
/// The Ctrl+C+C chord on Wayland, where no key events reach PopGuy: two CLIPBOARD owner changes less than
/// <see cref="WindowMs"/> apart (strict, as Core's DoubleTapDetector) are the two copies. A pure state machine fed
/// timestamps (milliseconds) by one thread, not thread-safe. Changes PopGuy caused itself never count and never arm:
/// the one right after <see cref="NotifyOwnWrite"/>, and any within <see cref="OwnCopyQuietMs"/> after
/// <see cref="NotifyOwnCopy"/> (its helper Ctrl+C). The sequences are carried as given; the caller decides which
/// number it feeds in (the chord's restore is keyed by what the first copy replaced).
/// </summary>
public sealed class OwnerChangeChord
{
    public const long WindowMs = 300;
    public const long OwnCopyQuietMs = 500;

    private long? _pendingAt;
    private uint? _pendingSequence;
    private bool _ownWritePending;
    private long? _ownCopyAt;

    /// <summary>PopGuy is about to write the clipboard: the next owner change is its own.</summary>
    public void NotifyOwnWrite() => _ownWritePending = true;

    /// <summary>PopGuy's helper just sent Ctrl+C at <paramref name="timestampMs"/>.</summary>
    public void NotifyOwnCopy(long timestampMs) => _ownCopyAt = timestampMs;

    public OwnerChangeStep OnOwnerChange(long timestampMs, uint? sequence)
    {
        if (_ownWritePending)
        {
            _ownWritePending = false;
            return OwnerChangeStep.None;
        }
        if (_ownCopyAt is { } copy && timestampMs - copy is >= 0 and <= OwnCopyQuietMs) return OwnerChangeStep.None;

        if (_pendingAt is { } first && timestampMs - first is >= 0 and < WindowMs)
        {
            var arming = _pendingSequence;
            Reset();
            return new OwnerChangeStep(true, arming, sequence);
        }
        _pendingAt = timestampMs;
        _pendingSequence = sequence;
        return OwnerChangeStep.None;
    }

    /// <summary>Discards the pending first change (the chord was turned off).</summary>
    public void Reset()
    {
        _pendingAt = null;
        _pendingSequence = null;
    }
}
