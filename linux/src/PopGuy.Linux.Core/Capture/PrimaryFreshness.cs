namespace PopGuy.Linux.Core.Capture;

/// <summary>Spike 2.3's measured PRIMARY freshness window.</summary>
public static class PrimaryFreshness
{
    /// <summary>The longest wait after mouse-up for the app's PRIMARY owner change (largest measured lag: about 50 ms).</summary>
    public const int WindowMs = 100;
}

/// <summary>
/// What was seen of PRIMARY around one mouse gesture. The backend exposes only an owner-change counter, so the watcher
/// records the counter at mouse-down, the counter at its last look and how long after mouse-up that look was (negative
/// before the release).
/// </summary>
/// <param name="SequenceAtPress">The PRIMARY counter when the button went down.</param>
/// <param name="SequenceObserved">The counter at the last look, at most <see cref="PrimaryFreshness.WindowMs"/> after mouse-up.</param>
/// <param name="ObservedMsAfterMouseUp">When that look happened, in ms relative to mouse-up.</param>
public readonly record struct PrimaryGesture(uint SequenceAtPress, uint SequenceObserved, long ObservedMsAfterMouseUp)
{
    /// <summary>
    /// PRIMARY holds this gesture's selection only when its owner changed after the press and the change was seen
    /// within the window. A stale owner (a deselect click that left the old PRIMARY, an unchanged counter) is never used.
    /// An app that re-selects identical text without re-asserting PRIMARY looks stale too: the pipeline then reads through
    /// AT-SPI or the policy-allowed copy, by design (no content-equality rule).
    /// </summary>
    public bool IsFresh => SequenceObserved != SequenceAtPress && ObservedMsAfterMouseUp <= PrimaryFreshness.WindowMs;
}
