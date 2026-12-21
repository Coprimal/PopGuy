using PopGuy.Core.Settings;
using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class KeySymMapTests
{
    private const ShortcutModifiers Ctrl = ShortcutModifiers.Control, Alt = ShortcutModifiers.Alt,
        Shift = ShortcutModifiers.Shift, Win = ShortcutModifiers.Win;

    [Fact]
    public void CtrlAltShiftI_RoundTripsThroughTheAccelerator()
    {
        var accelerator = KeySymMap.ToAccelerator(Ctrl | Alt | Shift, 0x49);
        Assert.Equal("<Control><Alt><Shift>i", accelerator);
        Assert.True(KeySymMap.TryParseAccelerator(accelerator!, out var modifiers, out var vk));
        Assert.Equal((Ctrl | Alt | Shift, 0x49u), (modifiers, vk));
    }

    [Theory]
    [InlineData(Ctrl | Shift, 0x35u, "<Control><Shift>5")]
    [InlineData(Alt | Win, 0x78u, "<Alt><Super>F9")]
    [InlineData(Ctrl | Alt | Shift | Win, 0x22u, "<Control><Alt><Shift><Super>Page_Down")]
    [InlineData(Ctrl | Alt, 0x20u, "<Control><Alt>space")]
    [InlineData(Ctrl | Alt, 0x67u, "<Control><Alt>KP_7")]
    [InlineData(Ctrl, 0x2Eu, "<Control>Delete")]
    public void RoundTrips(ShortcutModifiers modifiers, uint vk, string accelerator)
    {
        Assert.Equal(accelerator, KeySymMap.ToAccelerator(modifiers, vk));
        Assert.True(KeySymMap.TryParseAccelerator(accelerator, out var m, out var k));
        Assert.Equal((modifiers, vk), (m, k));
    }

    [Theory]
    [InlineData(0x49u, 0x69u)]
    [InlineData(0x31u, 0x31u)]
    [InlineData(0x70u, 0xFFBEu)]
    [InlineData(0x2Eu, 0xFFFFu)]
    [InlineData(0x60u, 0xFFB0u)]
    [InlineData(0xBAu, 0x3Bu)] // VK_OEM_1: the emoji picker's default Ctrl+;
    [InlineData(0xDEu, 0x27u)]
    public void KeysymRoundTrips(uint vk, uint keysym)
    {
        Assert.Equal(keysym, KeySymMap.ToKeysym(vk));
        Assert.Equal(vk, KeySymMap.FromKeysym(keysym));
    }

    [Fact]
    public void EmojiDefaultShortcutHasAnAccelerator() =>
        Assert.Equal("<Control>semicolon", KeySymMap.ToAccelerator(Ctrl, 0xBA));

    [Theory]
    [InlineData(0xE2u)] // VK_OEM_102: no US key
    [InlineData(0u)]
    [InlineData(0xFFFFFFFFu)]
    public void UnmappableKeysAreNull(uint vk)
    {
        Assert.Null(KeySymMap.ToKeysym(vk));
        Assert.Null(KeySymMap.ToAccelerator(Ctrl, vk));
    }

    [Fact]
    public void UnknownModifierBitsAreNull() =>
        Assert.Null(KeySymMap.ToAccelerator((ShortcutModifiers)0x10, 0x49));

    [Theory]
    [InlineData("")]
    [InlineData("<Control>")]
    [InlineData("<Control><Control>i")]
    [InlineData("<Hyper>i")]
    [InlineData("<Control>I")]
    [InlineData("<Control>Semicolon")]
    [InlineData("<Control>i<Alt>")]
    [InlineData("<Control")]
    public void OddAcceleratorsDoNotParse(string text)
    {
        Assert.False(KeySymMap.TryParseAccelerator(text, out var modifiers, out var vk));
        Assert.Equal((ShortcutModifiers.None, 0u), (modifiers, vk));
    }

    [Theory]
    [InlineData(Ctrl | Alt, 0x52u, "CTRL+ALT+r")]
    [InlineData(Ctrl | Alt | Shift | Win, 0x78u, "CTRL+ALT+SHIFT+LOGO+F9")]
    [InlineData(Alt, 0x20u, "ALT+space")]
    public void TriggerRoundTrips(ShortcutModifiers modifiers, uint vk, string trigger)
    {
        Assert.Equal(trigger, KeySymMap.ToTrigger(modifiers, vk));
        Assert.True(KeySymMap.TryParseTrigger(trigger, out var m, out var k));
        Assert.Equal((modifiers, vk), (m, k));
    }

    [Theory]
    [InlineData("")]
    [InlineData("CTRL+")]
    [InlineData("CTRL+CTRL+r")]
    [InlineData("NUM+r")]
    [InlineData("ctrl+r")]
    [InlineData("CTRL+R")]
    public void OddTriggersDoNotParse(string text) => Assert.False(KeySymMap.TryParseTrigger(text, out _, out _));
}
