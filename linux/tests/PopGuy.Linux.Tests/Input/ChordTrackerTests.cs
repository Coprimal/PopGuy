using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class ChordTrackerTests
{
    private const uint C = WinKeys.C;

    // One Ctrl+C tap (press then release) at t; Ctrl held.
    private static ChordStep Tap(ChordTracker tracker, uint t, uint? sequence = 1)
    {
        var step = tracker.Handle(t, true, C, false, true, sequence);
        tracker.Handle(t + 40, false, C, false, true, null);
        return step;
    }

    [Fact]
    public void TwentyPairs_Fire20Times()
    {
        var tracker = new ChordTracker();
        var fires = 0;
        for (uint i = 0; i < 20; i++)
        {
            var t = 10_000 * (i + 1);
            Assert.False(Tap(tracker, t).Fired);
            if (Tap(tracker, t + 150).Fired) fires++;
        }
        Assert.Equal(20, fires);
    }

    [Fact]
    public void TwentySingles_FireNever()
    {
        var tracker = new ChordTracker();
        var fires = 0;
        for (uint i = 0; i < 20; i++)
            if (Tap(tracker, 10_000 * (i + 1)).Fired) fires++;
        Assert.Equal(0, fires);
    }

    [Fact]
    public void FourQuickTaps_FireTwice()
    {
        var tracker = new ChordTracker();
        var fires = new uint[] { 0, 100, 200, 300 }.Count(t => Tap(tracker, 1_000 + t).Fired);
        Assert.Equal(2, fires);
    }

    [Fact]
    public void GapOf320Ms_DoesNotFire() => Assert.False(Pair(320));

    [Fact]
    public void GapUnderTheWindow_Fires() => Assert.True(Pair(299));

    [Fact]
    public void GapOfExactlyTheWindow_DoesNotFire() => Assert.False(Pair(300));

    private static bool Pair(uint gap)
    {
        var tracker = new ChordTracker();
        Tap(tracker, 5_000);
        return Tap(tracker, 5_000 + gap).Fired;
    }

    [Fact]
    public void HeldKey_RepeatsNeverFire()
    {
        var tracker = new ChordTracker();
        var fired = false;
        for (uint t = 0; t < 1_500; t += 30) fired |= tracker.Handle(1_000 + t, true, C, false, true, 1).Fired;
        Assert.False(fired);
    }

    [Fact]
    public void MarkerKeys_NeverFire_AndDoNotArm()
    {
        var tracker = new ChordTracker();
        Assert.False(tracker.Handle(1_000, true, C, true, true, 1).Fired);
        tracker.Handle(1_030, false, C, true, true, null);
        Assert.False(tracker.Handle(1_100, true, C, true, true, 2).Fired);
        // A real tap right after the synthetic ones is a first tap, not a second.
        Assert.False(Tap(tracker, 1_200).Fired);
    }

    [Fact]
    public void AnyOtherKey_ResetsThePendingTap()
    {
        var tracker = new ChordTracker();
        Tap(tracker, 1_000);
        tracker.Handle(1_050, true, ChordTracker.OtherKey, false, true, null);
        tracker.Handle(1_060, false, ChordTracker.OtherKey, false, true, null);
        Assert.False(Tap(tracker, 1_100).Fired);
    }

    [Fact]
    public void ReleasingAndRepressingCtrl_BetweenTaps_StillFires()
    {
        var tracker = new ChordTracker();
        Tap(tracker, 1_000);
        tracker.Handle(1_060, false, WinKeys.LControl, false, false, null);
        tracker.Handle(1_100, true, WinKeys.LControl, false, false, null);
        Assert.True(Tap(tracker, 1_150).Fired);
    }

    [Fact]
    public void WithoutCtrlOnly_CIsNotTheChordKey()
    {
        var tracker = new ChordTracker();
        // Ctrl+Shift+C (ctrlOnly false) twice.
        tracker.Handle(1_000, true, C, false, false, 1);
        tracker.Handle(1_040, false, C, false, false, null);
        Assert.False(tracker.Handle(1_100, true, C, false, false, 2).Fired);
    }

    [Fact]
    public void Fire_CarriesBothTapsSequenceNumbers()
    {
        var tracker = new ChordTracker();
        Tap(tracker, 1_000, sequence: 7);
        var step = Tap(tracker, 1_150, sequence: 8);
        Assert.True(step.Fired);
        Assert.Equal(7u, step.Arming);
        Assert.Equal(8u, step.Second);
    }

    [Fact]
    public void FirstTapWithoutSequence_FiresWithNullArming()
    {
        var tracker = new ChordTracker();
        Tap(tracker, 1_000, sequence: null);
        var step = Tap(tracker, 1_150, sequence: 8);
        Assert.True(step.Fired);
        Assert.Null(step.Arming);
    }

    [Fact]
    public void Reset_DropsThePendingTap()
    {
        var tracker = new ChordTracker();
        Tap(tracker, 1_000);
        tracker.Reset();
        Assert.False(Tap(tracker, 1_100).Fired);
    }

    [Fact]
    public void TimestampWrap_IsHarmless()
    {
        var tracker = new ChordTracker();
        Tap(tracker, uint.MaxValue - 50);
        Assert.True(Tap(tracker, 60).Fired);
    }
}
