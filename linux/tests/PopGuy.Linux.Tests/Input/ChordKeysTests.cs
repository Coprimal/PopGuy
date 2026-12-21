using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class ChordKeysTests
{
    [Fact]
    public void EveryChord_HasKeys()
    {
        foreach (var chord in Enum.GetValues<KeyChord>())
            Assert.NotEqual(0u, ChordKeys.For(chord).Key);
    }

    [Theory]
    [InlineData(KeyChord.CtrlC, new[] { ChordKeys.ControlL }, ChordKeys.LatinC)]
    [InlineData(KeyChord.CtrlV, new[] { ChordKeys.ControlL }, ChordKeys.LatinV)]
    [InlineData(KeyChord.CtrlShiftV, new[] { ChordKeys.ControlL, ChordKeys.ShiftL }, ChordKeys.LatinV)]
    [InlineData(KeyChord.ShiftInsert, new[] { ChordKeys.ShiftL }, ChordKeys.Insert)]
    [InlineData(KeyChord.Enter, new uint[0], ChordKeys.Return)]
    public void Chord_NeedsModifiersThenKey(KeyChord chord, uint[] modifiers, uint key)
    {
        var keys = ChordKeys.For(chord);
        Assert.Equal(modifiers, keys.Modifiers);
        Assert.Equal(key, keys.Key);
    }

    [Fact]
    public void ChordModifiers_AreAllReleasedAsHeld()
    {
        foreach (var chord in Enum.GetValues<KeyChord>())
            foreach (var m in ChordKeys.For(chord).Modifiers)
                Assert.Contains(m, ChordKeys.HeldModifierCandidates);
    }

    [Fact]
    public void UnknownChord_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ChordKeys.For((KeyChord)99));
}
