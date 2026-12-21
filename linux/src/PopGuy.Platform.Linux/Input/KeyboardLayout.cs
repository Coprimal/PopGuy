using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Input;

/// <summary>The current X keyboard layout, read on PopGuy's own X connection (XWayland in a Wayland session).</summary>
public static class KeyboardLayout
{
    /// <summary>
    /// The virtual key of X keycode <paramref name="keycode"/> without Shift (the keysym of the first group, level 0):
    /// Shift+2 gives the "2" key where the shifted keysym ("at") has no virtual key. Null when the keycode is out of
    /// range, X is unreachable or the keysym is not one <see cref="KeySymMap"/> maps.
    /// </summary>
    public static uint? UnshiftedVirtualKey(uint keycode)
    {
        if (keycode is < 8 or > 255) return null;
        if (!X11.TryRun(d => (uint)X11.XkbKeycodeToKeysym(d, (byte)keycode, 0, 0), out var keysym, out var error) || error != 0)
            return null;
        return keysym == 0 ? null : KeySymMap.FromKeysym(keysym);
    }
}
