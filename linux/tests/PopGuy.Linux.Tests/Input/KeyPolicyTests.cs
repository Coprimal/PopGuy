using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class KeyPolicyTests
{
    [Fact]
    public void WatchedKeysyms_MapEachKeysymOnce()
    {
        Assert.Equal(WinKeys.WatchedKeysyms.Count, WinKeys.WatchedKeysyms.Select(k => k.Keysym).Distinct().Count());
    }

    [Theory]
    [InlineData(WinKeys.C, true)]
    [InlineData(WinKeys.Escape, true)]
    [InlineData(WinKeys.LControl, true)]
    [InlineData(WinKeys.RWin, true)]
    [InlineData(WinKeys.PageUp, true)]
    [InlineData(WinKeys.Down, true)]
    [InlineData(0x50 /* P */, false)]
    [InlineData(WinKeys.Return, false)]
    public void IsWatched_PublishesOnlyTheWatchedKeys(uint vk, bool expected) =>
        Assert.Equal(expected, new KeyPolicy().IsWatched(vk, true, false));

    [Fact]
    public void A_IsWatchedOnlyWithCtrl_AndItsReleaseFollows()
    {
        var policy = new KeyPolicy();
        Assert.False(policy.IsWatched(WinKeys.A, true, false));
        Assert.False(policy.IsWatched(WinKeys.A, false, false));
        Assert.True(policy.IsWatched(WinKeys.A, true, true));
        Assert.True(policy.IsWatched(WinKeys.A, false, false));
        Assert.False(policy.IsWatched(WinKeys.A, false, false));
    }

    [Fact]
    public void UserModifiers_TracksSidesAndGenericKeys()
    {
        var m = new UserModifiers();
        Assert.False(m.Any);
        m.Track(WinKeys.RControl, true);
        Assert.True(m.IsDown(WinKeys.Control));
        Assert.True(m.IsDown(WinKeys.RControl));
        Assert.False(m.IsDown(WinKeys.LControl));
        Assert.False(m.IsDown(WinKeys.Shift));
        Assert.True(m.ControlDown);
        m.Track(WinKeys.RControl, false);
        Assert.False(m.Any);
    }

    [Fact]
    public void UserModifiers_IgnoresNonModifiers()
    {
        var m = new UserModifiers();
        m.Track(WinKeys.C, true);
        Assert.False(m.Any);
        Assert.False(m.IsDown(WinKeys.C));
    }
}
