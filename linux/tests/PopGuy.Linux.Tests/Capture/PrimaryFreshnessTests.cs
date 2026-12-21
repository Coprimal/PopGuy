using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public class PrimaryFreshnessTests
{
    // Sequence 7 at the press. Spike 2.3: a PRIMARY owner change between mouse-down and 100 ms after mouse-up is the user's selection.
    [Theory]
    [InlineData(8u, -30L)] // Text Editor: the owner changes before the release
    [InlineData(8u, 50L)] // Firefox, terminals: after the release
    [InlineData(9u, 100L)] // exactly at the window limit
    public void OwnerChangeAfterPress_WithinWindow_IsUsed(uint observed, long afterUpMs) =>
        Assert.True(new PrimaryGesture(7, observed, afterUpMs).IsFresh);

    [Fact]
    public void StaleOwner_NoChangeSincePress_IsNotUsed() =>
        // A change before the press is already in the sequence taken at the press (deselect click that kept PRIMARY).
        Assert.False(new PrimaryGesture(7, 7, 100).IsFresh);

    [Fact]
    public void OwnerChangeAfterWindow_IsNotUsed() =>
        Assert.False(new PrimaryGesture(7, 8, PrimaryFreshness.WindowMs + 1).IsFresh);
}
