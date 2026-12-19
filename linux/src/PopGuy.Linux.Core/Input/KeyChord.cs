namespace PopGuy.Linux.Core.Input;

/// <summary>
/// The key chords PopGuy sends to the focused app. Separate from the GNOME helper contract's key enum: the helper
/// enum is a wire format and may omit values (ShiftInsert is X11 only).
/// </summary>
public enum KeyChord
{
    /// <summary>Ctrl+C (copy).</summary>
    CtrlC,
    /// <summary>Ctrl+V (paste).</summary>
    CtrlV,
    /// <summary>Ctrl+Shift+V (paste in terminals).</summary>
    CtrlShiftV,
    /// <summary>The Enter key. Not supported by the GNOME Wayland (Shell) backend: SendKeys returns false there.</summary>
    Enter,
    /// <summary>Shift+Insert (paste from the primary selection). X11 only.</summary>
    ShiftInsert,
}
