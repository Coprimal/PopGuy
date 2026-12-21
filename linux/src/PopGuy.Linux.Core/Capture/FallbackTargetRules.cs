namespace PopGuy.Linux.Core.Capture;

/// <summary>The pure target rules of the synthetic-copy fallback: which processes may never receive a synthetic Ctrl+C.</summary>
public static class FallbackTargetRules
{
    // Code editors that host an integrated terminal (xterm.js), by comm: the same set as the Windows HiddenSelectionEditors.
    private static readonly HashSet<string> TerminalHostEditors = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code-insiders", "code-oss", "codium", "vscodium", "cursor", "windsurf",
    };

    // Viewers that forward the keys to another machine or VM (untested names: from memory, matched by comm or WM_CLASS).
    private static readonly HashSet<string> RemoteDesktopNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vncviewer", "xtigervncviewer", "tigervnc", "vinagre", "remmina", "krdc", "gnome-connections",
        "xfreerdp", "xfreerdp3", "wlfreerdp", "wlfreerdp3", "sdl-freerdp", "sdl-freerdp3", "rdesktop",
        "virt-viewer", "remote-viewer", "virt-manager", "spicy", "anydesk", "rustdesk", "teamviewer", "teamviewer_desktop",
        "parsecd", "moonlight", "moonlight-qt", "x2goclient", "nxplayer", "vmware", "vmware-vmx", "vmplayer",
        "virtualbox", "virtualboxvm", "qemu-system-aarch64", "qemu-system-x86_64",
    };

    private const int CommMaxLength = 15;

    private static readonly char[] ClassSeparators = ['\0', ',', ' '];

    // A code editor whose focused-element hint names one of these is an editor pane (no AT-SPI role label does today).


    /// <summary>
    /// Why no synthetic key may go to this target, whatever the selection: "console" for a terminal, "remoteDesktop",
    /// "unknownProcess" (no verified process name: fail closed), "integratedTerminal" (a code editor's focused element is a
    /// terminal); null otherwise. Pure. A code editor is judged by its focused element, not by <paramref name="hasPtyChild"/>
    /// (its integrated terminal's shell sits under it whatever pane has the focus).
    /// </summary>
    public static string? UnsafeTargetReason(string? windowClass, string? processName, string? focusedElementHint, bool hasPtyChild = false)
    {
        var isEditorHost = HostsXtermTerminals(processName);
        if (PasteChord.IsTerminal(processName, windowClass, hasPtyChild && !isEditorHost)) return "console";
        if (IsRemoteDesktop(processName, windowClass)) return "remoteDesktop";
        if (string.IsNullOrWhiteSpace(processName)) return "unknownProcess";
        if (focusedElementHint is not null
            && (focusedElementHint.Contains("xterm", StringComparison.OrdinalIgnoreCase)
                || focusedElementHint.Equals("terminal", StringComparison.OrdinalIgnoreCase)))
            return "integratedTerminal";
        return null;
    }

    /// <summary>True for a code editor that hosts an integrated terminal (code, code-insiders, code-oss, codium, vscodium, cursor, windsurf): its copy is allowed only when the focus is positively an editor.</summary>
    public static bool HostsXtermTerminals(string? processName) => MatchesName(TerminalHostEditors, processName);

    private static bool IsRemoteDesktop(string? comm, string? windowClass)
    {
        if (MatchesName(RemoteDesktopNames, comm) || (comm is not null && comm.StartsWith("qemu-system", StringComparison.OrdinalIgnoreCase))) return true;
        if (!string.IsNullOrEmpty(windowClass))
            foreach (var part in windowClass.Split(ClassSeparators, StringSplitOptions.RemoveEmptyEntries))
                if (RemoteDesktopNames.Contains(part)) return true;
        return false;
    }

    // Exact, or the 15-character comm the kernel cut from a longer name.
    private static bool MatchesName(HashSet<string> table, string? comm)
    {
        if (string.IsNullOrWhiteSpace(comm)) return false;
        var name = comm.Trim();
        if (table.Contains(name)) return true;
        return name.Length == CommMaxLength
            && table.Any(entry => entry.Length > CommMaxLength && entry.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }
}
