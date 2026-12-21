using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Core.Capture;

/// <summary>The paste chord for a target app and whether the caller must own PRIMARY as well as CLIPBOARD.</summary>
public sealed record PasteChordInfo(KeyChord Chord, bool NeedsPrimary);

/// <summary>
/// Chooses how to paste into, and whether to synthesize a copy in, the focused app. Terminals paste with
/// Ctrl+Shift+V (xterm: Shift+Insert, which reads PRIMARY) and never get a synthetic Ctrl+C, which would send SIGINT.
/// </summary>
public static class PasteChord
{
    private static readonly HashSet<string> CtrlShiftVTerminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "gnome-terminal-server", "org.gnome.Terminal", "kgx", "org.gnome.Console", "ptyxis", "org.gnome.Ptyxis",
        "konsole", "org.kde.konsole", "alacritty", "kitty", "wezterm-gui", "org.wezfurlong.wezterm", "tilix",
        "com.gexperts.Tilix", "terminator", "foot", "xfce4-terminal",
        "gnome-console", "ghostty", "com.mitchellh.ghostty", "sakura", "lxterminal", "mate-terminal",
        "qterminal", "terminology", "guake", "yakuake", "org.kde.yakuake", "contour", "rio", "tabby", "deepin-terminal",
        "cool-retro-term", "io.elementary.terminal", "blackbox", "com.raggesilver.BlackBox",
    };

    // xterm only pastes the clipboard with Shift+Insert from PRIMARY (spike 2.3).
    private static readonly HashSet<string> ShiftInsertTerminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "xterm", "uxterm", "st", "st-256color", "urxvt", "urxvtd", "urxvt256c", "rxvt", "rxvt-unicode",
    };

    // The kernel truncates /proc/<pid>/comm to 15 characters.
    private const int CommMaxLength = 15;

    private static readonly char[] ClassSeparators = ['\0', ',', ' '];

    /// <summary>
    /// The chord to paste with. <paramref name="comm"/> is the process name, <paramref name="wmClassOrAppId"/> the WM_CLASS or
    /// Wayland app id, <paramref name="hasPtyChild"/> whether the window's process has a child on a pseudo terminal.
    /// </summary>
    public static KeyChord Resolve(string? comm, string? wmClassOrAppId, bool hasPtyChild = false) =>
        Describe(comm, wmClassOrAppId, hasPtyChild).Chord;

    /// <summary>
    /// The paste chord plus whether PRIMARY must hold the text too. A terminal known only by structure
    /// (<paramref name="hasPtyChild"/>, name not in the table) gets Ctrl+Shift+V, the most common terminal paste.
    /// </summary>
    public static PasteChordInfo Describe(string? comm, string? wmClassOrAppId, bool hasPtyChild = false)
    {
        if (Matches(ShiftInsertTerminals, comm, wmClassOrAppId))
            return new PasteChordInfo(KeyChord.ShiftInsert, true);
        if (Matches(CtrlShiftVTerminals, comm, wmClassOrAppId))
            return new PasteChordInfo(KeyChord.CtrlShiftV, false);
        return hasPtyChild ? new PasteChordInfo(KeyChord.CtrlShiftV, false) : new PasteChordInfo(KeyChord.CtrlV, false);
    }

    /// <summary>True when the paste chord reads PRIMARY, so the caller must own PRIMARY and CLIPBOARD with the same text.</summary>
    public static bool RequiresPrimaryToo(KeyChord chord) => chord == KeyChord.ShiftInsert;

    /// <summary>True for every known terminal (xterm included) and for any window whose process has a child on a pty (<paramref name="hasPtyChild"/>).</summary>
    public static bool IsTerminal(string? comm, string? wmClassOrAppId, bool hasPtyChild = false) =>
        hasPtyChild || Matches(ShiftInsertTerminals, comm, wmClassOrAppId) || Matches(CtrlShiftVTerminals, comm, wmClassOrAppId);

    /// <summary>The chord for a synthetic copy: null for a terminal (Ctrl+C would interrupt the running program), Ctrl+C otherwise.</summary>
    public static KeyChord? CopyChord(bool isTerminal) => isTerminal ? null : KeyChord.CtrlC;

    private static bool Matches(HashSet<string> table, string? comm, string? wmClassOrAppId)
    {
        if (!string.IsNullOrWhiteSpace(comm))
        {
            var c = comm.Trim();
            if (table.Contains(c)) return true;
            if (c.Length == CommMaxLength)
                foreach (var entry in table)
                    if (entry.Length > CommMaxLength && entry.StartsWith(c, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (!string.IsNullOrEmpty(wmClassOrAppId))
            foreach (var part in wmClassOrAppId.Split(ClassSeparators, StringSplitOptions.RemoveEmptyEntries))
                if (table.Contains(part)) return true;
        return false;
    }
}
