using PopGuy.Linux.Core.Windowing;

namespace PopGuy.Linux.Tests.Windowing;

public sealed class TopWindowSelectorTests
{
    private static WindowCandidate W(nint id, bool normal = true, bool hidden = false, uint pid = 100, string? title = "t", bool own = false) =>
        new(id, normal, hidden, pid, title, own);

    [Fact]
    public void PicksFirstEligibleFromTheTop() =>
        Assert.Equal(3, TopWindowSelector.Pick([W(1, normal: false), W(2, hidden: true), W(3), W(4)], ownPid: 50));

    [Fact]
    public void SkipsOwnProcessAndEmptyTitles() =>
        Assert.Equal(4, TopWindowSelector.Pick([W(1, pid: 50), W(2, title: null), W(3, title: "  "), W(4)], ownPid: 50));

    [Fact]
    public void ReturnsZeroWhenNoneQualifies() =>
        Assert.Equal(0, TopWindowSelector.Pick([W(1, hidden: true)], ownPid: 50));

    [Fact]
    public void SkipsOwnRegisteredWindowWhateverItsPid() =>
        Assert.Equal(2, TopWindowSelector.Pick([W(1, pid: 7, own: true), W(2, pid: 7)], ownPid: 50));

    [Fact]
    public void UnknownPidIsNeverOwn() =>
        Assert.Equal(1, TopWindowSelector.Pick([W(1, pid: 0), W(2)], ownPid: 50));
}
