namespace PopGuy.Linux.Core.Input;

/// <summary>
/// The Windows virtual-key codes the shared App expects in a key event, and the X keysyms that map to them. Only the
/// keys PopGuy watches are mapped; everything else is published without a code (see <see cref="KeyPolicy"/>).
/// </summary>
public static class WinKeys
{
    public const uint Return = 0x0D, Escape = 0x1B;
    public const uint PageUp = 0x21, PageDown = 0x22, End = 0x23, Home = 0x24, Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28;
    public const uint A = 0x41, C = 0x43;
    public const uint Shift = 0x10, Control = 0x11, Menu = 0x12;
    public const uint LWin = 0x5B, RWin = 0x5C;
    public const uint LShift = 0xA0, RShift = 0xA1, LControl = 0xA2, RControl = 0xA3, LMenu = 0xA4, RMenu = 0xA5;

    /// <summary>Every watched key as (keysym, virtual key). A backend resolves each keysym to the keycodes of the current layout.</summary>
    public static IReadOnlyList<(uint Keysym, uint VirtualKey)> WatchedKeysyms { get; } =
    [
        (ChordKeys.ControlL, LControl), (ChordKeys.ControlR, RControl),
        (ChordKeys.ShiftL, LShift), (ChordKeys.ShiftR, RShift),
        (ChordKeys.AltL, LMenu), (ChordKeys.AltR, RMenu), (ChordKeys.IsoLevel3Shift, RMenu),
        (ChordKeys.SuperL, LWin), (ChordKeys.SuperR, RWin),
        (ChordKeys.LatinC, C), (0x61, A),
        (0xFF1B, Escape), (ChordKeys.Return, Return), (0xFF8D /* KP_Enter */, Return),
        (0xFF55, PageUp), (0xFF56, PageDown), (0xFF57, End), (0xFF50, Home),
        (0xFF51, Left), (0xFF52, Up), (0xFF53, Right), (0xFF54, Down),
    ];
}

/// <summary>
/// What a key event may carry. Only the keys PopGuy watches (every modifier, C, Esc, the navigation keys, A pressed while
/// Ctrl is down with its release, and Return for the Enter swallow) keep their code; any other key becomes
/// <c>OtherKey</c> (code 0), so nothing downstream ever holds what the user types. Same rule as the Windows hook.
/// Not thread-safe: the one input thread.
/// </summary>
public sealed class KeyPolicy
{
    private bool _selectAllKeyDown;

    /// <summary>Whether the code of <paramref name="vk"/> is published. <paramref name="ctrlDown"/>: a Ctrl key is held.</summary>
    public bool IsWatched(uint vk, bool isDown, bool ctrlDown)
    {
        if (vk is WinKeys.C or WinKeys.Escape || UserModifiers.IsModifier(vk) || vk is >= WinKeys.PageUp and <= WinKeys.Down) return true;
        if (vk == WinKeys.A)
        {
            if (isDown && ctrlDown)
            {
                _selectAllKeyDown = true;
                return true;
            }
            if (!isDown && _selectAllKeyDown)
            {
                _selectAllKeyDown = false;
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Which modifier keys the user holds, as a sided bit table (left at even bits, right at odd bits), with the Windows
/// semantics of <c>IsUserKeyDown</c>: a sided virtual key asks for that key, a generic one (Ctrl, Shift, Alt) for either
/// side; any other key is false. One writer (the input thread), any reader.
/// </summary>
public sealed class UserModifiers
{
    private int _bits;

    /// <summary>The bit of a sided modifier; 0 for anything else.</summary>
    private static int Bit(uint vk) => vk switch
    {
        WinKeys.LControl => 1 << 0,
        WinKeys.RControl => 1 << 1,
        WinKeys.LShift => 1 << 2,
        WinKeys.RShift => 1 << 3,
        WinKeys.LMenu => 1 << 4,
        WinKeys.RMenu => 1 << 5,
        WinKeys.LWin => 1 << 6,
        WinKeys.RWin => 1 << 7,
        _ => 0,
    };

    /// <summary>The bits of <paramref name="vk"/>: both sides for a generic key, 0 for a non-modifier.</summary>
    private static int Mask(uint vk) => vk switch
    {
        WinKeys.Control => Bit(WinKeys.LControl) | Bit(WinKeys.RControl),
        WinKeys.Shift => Bit(WinKeys.LShift) | Bit(WinKeys.RShift),
        WinKeys.Menu => Bit(WinKeys.LMenu) | Bit(WinKeys.RMenu),
        _ => Bit(vk),
    };

    public static bool IsModifier(uint vk) => Mask(vk) != 0;

    /// <summary>True while any modifier is held by the user.</summary>
    public bool Any => Volatile.Read(ref _bits) != 0;

    /// <summary>True while a Ctrl key is held by the user.</summary>
    public bool ControlDown => IsDown(WinKeys.Control);

    public bool IsDown(uint vk)
    {
        var mask = Mask(vk);
        return mask != 0 && (Volatile.Read(ref _bits) & mask) != 0;
    }

    /// <summary>Records a press or release of <paramref name="vk"/>; a no-op for a non-modifier. Input thread only.</summary>
    public void Track(uint vk, bool isDown)
    {
        var mask = Mask(vk);
        if (mask == 0) return;
        var state = Volatile.Read(ref _bits);
        Volatile.Write(ref _bits, isDown ? state | mask : state & ~mask);
    }
}
