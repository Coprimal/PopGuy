using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class ShortcutPressFilterTests
{
    private const string Key = "record";

    [Fact]
    public void HeldKeyRepeats_YieldOnePress()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Key, 1000));
        Assert.False(filter.Activated(Key, 1500));
        Assert.False(filter.Activated(Key, 1533));
        Assert.False(filter.Activated(Key, 3000));
    }

    [Fact]
    public void DeactivatedActivatedPairUnder40Ms_IsARepeat()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Key, 1000));
        filter.Deactivated(Key, 1500);
        Assert.False(filter.Activated(Key, 1520));
    }

    [Fact]
    public void ReleaseThenPressAfter40Ms_IsANewPress()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Key, 1000));
        filter.Deactivated(Key, 1500);
        Assert.True(filter.Activated(Key, 1540));
    }

    [Fact]
    public void NoDeactivated_HeldWaitExpires()
    {
        var filter = new ShortcutPressFilter { HeldWait = 1000 };
        Assert.True(filter.Activated(Key, 0));
        Assert.False(filter.Activated(Key, 999));
        Assert.True(filter.Activated(Key, 2000));
    }

    [Fact]
    public void PressUnder400MsAfterThePreviousOne_IsRefused()
    {
        var filter = new ShortcutPressFilter();
        Assert.True(filter.Activated(Key, 0));
        filter.Deactivated(Key, 100);
        Assert.False(filter.Activated(Key, 300));
        filter.Deactivated(Key, 350);
        Assert.True(filter.Activated(Key, 400));
    }

    [Fact]
    public void ReleaseWait_HeldThenReleased()
    {
        var filter = new ShortcutPressFilter { HeldWait = 1000 };
        Assert.Null(filter.ReleaseWait(Key, 0));
        filter.Activated(Key, 0);
        Assert.Equal(600, filter.ReleaseWait(Key, 400));
        filter.Deactivated(Key, 500);
        Assert.Equal(ShortcutPressFilter.ReleaseSettle - 50, filter.ReleaseWait(Key, 550));
        Assert.Equal(0, filter.ReleaseWait(Key, 700));
        Assert.Null(filter.ReleaseWait(Key, 800));
    }

    [Fact]
    public void ReleaseWait_NoDeactivated_EndsAfterHeldWait()
    {
        var filter = new ShortcutPressFilter { HeldWait = 1000 };
        filter.Activated(Key, 0);
        Assert.Equal(0, filter.ReleaseWait(Key, 1000));
    }
}
