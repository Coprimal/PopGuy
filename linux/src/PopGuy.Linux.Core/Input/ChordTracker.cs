using PopGuy.Core.Toolbar;

namespace PopGuy.Linux.Core.Input;

/// <summary>What <see cref="ChordTracker.Handle"/> saw.</summary>
/// <param name="Fired">The key completed the Ctrl+C+C chord.</param>
/// <param name="Arming">When fired: the clipboard sequence number the first tap saw (before its copy); null when the first tap had none.</param>
/// <param name="Second">When fired: the clipboard sequence number the second tap saw (before its copy); null when it had none.</param>
public readonly record struct ChordStep(bool Fired, uint? Arming, uint? Second)
{
    public static ChordStep None => default;
}

/// <summary>
/// The Ctrl+C+C chord rules of the Windows ChordMonitor, as a pure state machine fed one key event at a time by the
/// input thread (not thread-safe). Only key-downs of non-modifier keys reach Core's <see cref="DoubleTapDetector"/> (300 ms,
/// strict): never PopGuy's own synthetic keys, never a modifier (re-pressing Ctrl between the taps must not reset it), never
/// an auto-repeat (a key-down for a key already down). The chord key is C with Ctrl held and no Shift, Alt or Win; any other
/// key-down resets the pending tap. The caller decides when the chord is off (<see cref="Reset"/>).
/// </summary>
public sealed class ChordTracker
{
    private readonly DoubleTapDetector _detector = new();

    /// <summary>The watched keys held down, to drop auto-repeats.</summary>
    private readonly HashSet<uint> _down = [];

    private uint? _arming;

    /// <param name="timestampMs">The event's time in milliseconds (wraps harmlessly).</param>
    /// <param name="isDown">A press, else a release.</param>
    /// <param name="virtualKey">The published key code, or <see cref="OtherKey"/> (0) for a key that is not watched.</param>
    /// <param name="isPopGuyMarker">PopGuy's own synthetic key (already resolved by the input thread).</param>
    /// <param name="ctrlOnly">The user holds Ctrl and none of Shift, Alt, Win.</param>
    /// <param name="clipboardSequence">On a C press with Ctrl down: the clipboard sequence before the app copies.</param>
    public ChordStep Handle(uint timestampMs, bool isDown, uint virtualKey, bool isPopGuyMarker, bool ctrlOnly, uint? clipboardSequence)
    {
        if (isPopGuyMarker) return ChordStep.None;
        if (!isDown)
        {
            _down.Remove(virtualKey);
            return ChordStep.None;
        }
        if (UserModifiers.IsModifier(virtualKey)) return ChordStep.None;
        // An unwatched key has no code to track; its repeats only reset an already reset detector.
        if (virtualKey != OtherKey && !_down.Add(virtualKey)) return ChordStep.None;

        var isChordKey = virtualKey == WinKeys.C && ctrlOnly;
        if (!_detector.Handle(timestampMs, isChordKey))
        {
            _arming = isChordKey ? clipboardSequence : null;
            return ChordStep.None;
        }
        var arming = _arming;
        _arming = null;
        return new ChordStep(true, arming, clipboardSequence);
    }

    /// <summary>Discards the pending first tap (the chord was turned off).</summary>
    public void Reset()
    {
        _detector.Reset();
        _arming = null;
    }

    /// <summary>The code of a key that is not watched (same value as <c>KeyEvent.OtherKey</c>, which Platform owns).</summary>
    public const uint OtherKey = 0;
}
