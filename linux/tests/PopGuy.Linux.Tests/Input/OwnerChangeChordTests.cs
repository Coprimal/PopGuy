using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class OwnerChangeChordTests
{
    [Fact]
    public void TwoChangesInsideTheWindow_Fire()
    {
        var chord = new OwnerChangeChord();
        Assert.False(chord.OnOwnerChange(1000, 5).Fired);
        var step = chord.OnOwnerChange(1200, 6);
        Assert.True(step.Fired);
        Assert.Equal((5u, 6u), (step.ArmingSequence, step.SecondSequence));
    }

    [Fact]
    public void OneChange_DoesNotFire() => Assert.False(new OwnerChangeChord().OnOwnerChange(1000, 5).Fired);

    [Fact]
    public void AChangeWithin500MsAfterOwnCopy_DoesNotCompleteAChord()
    {
        var chord = new OwnerChangeChord();
        chord.OnOwnerChange(1000, 5);
        chord.NotifyOwnCopy(1100);
        Assert.False(chord.OnOwnerChange(1300, 6).Fired);
        // The ignored change did not arm either: the next real change is a first tap.
        Assert.False(chord.OnOwnerChange(1700, 7).Fired);
    }

    [Fact]
    public void AChangeAfter500MsOfOwnCopy_Counts()
    {
        var chord = new OwnerChangeChord();
        chord.NotifyOwnCopy(1000);
        Assert.False(chord.OnOwnerChange(1501, 5).Fired);
        Assert.True(chord.OnOwnerChange(1600, 6).Fired);
    }

    [Fact]
    public void OwnWrite_MarksOnlyTheNextChange()
    {
        var chord = new OwnerChangeChord();
        chord.NotifyOwnWrite();
        Assert.False(chord.OnOwnerChange(1000, 5).Fired);
        Assert.False(chord.OnOwnerChange(1100, 6).Fired); // first real change
        Assert.True(chord.OnOwnerChange(1200, 7).Fired);
    }

    [Fact]
    public void OwnWrite_BetweenTwoChanges_DoesNotCompleteTheChord()
    {
        var chord = new OwnerChangeChord();
        chord.OnOwnerChange(1000, 5);
        chord.NotifyOwnWrite();
        Assert.False(chord.OnOwnerChange(1100, 6).Fired);
    }

    [Fact]
    public void ThreeChanges_FireOnceThenRearm()
    {
        var chord = new OwnerChangeChord();
        chord.OnOwnerChange(1000, 1);
        Assert.True(chord.OnOwnerChange(1100, 2).Fired);
        Assert.False(chord.OnOwnerChange(1200, 3).Fired);
        Assert.True(chord.OnOwnerChange(1300, 4).Fired);
    }

    [Fact]
    public void GapOfTheWindowOrMore_ExpiresTheFirstChange()
    {
        var chord = new OwnerChangeChord();
        chord.OnOwnerChange(1000, 1);
        Assert.False(chord.OnOwnerChange(1300, 2).Fired); // strict 300 ms, as DoubleTapDetector
        Assert.True(chord.OnOwnerChange(1400, 3).Fired);
    }

    [Fact]
    public void UnknownSequencesAreCarriedAsNull()
    {
        var chord = new OwnerChangeChord();
        chord.OnOwnerChange(1000, null);
        var step = chord.OnOwnerChange(1100, null);
        Assert.True(step.Fired);
        Assert.Null(step.ArmingSequence);
    }
}
