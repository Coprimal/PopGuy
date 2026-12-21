using System.Diagnostics;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Linux.Core.SystemServices;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>
/// Start at login (macOS <c>SMAppService.mainApp</c>, the Windows Run value): the autostart entry
/// <c>$XDG_CONFIG_HOME/autostart/dinh.thi.PopGuy.desktop</c> (fallback <c>~/.config</c>). Its <c>Exec</c> is
/// <c>$APPIMAGE</c> when <see cref="AppImageTrust"/> trusts it, else <c>/usr/bin/popguy</c> when that exists (the .deb),
/// else the running binary, quoted by <see cref="DesktopExec"/>. There is no tray argument: PopGuy always starts in the
/// tray, as on Windows (and the DEBUG head treats any <c>--</c> argument as a harness run). The file is the only record
/// (settings.json has no flag). An entry that starts another copy (an older install, a dev build) reads as off; turning
/// it on replaces it. Every call may throw <see cref="IOException"/>, <see cref="UnauthorizedAccessException"/> or
/// <see cref="InvalidOperationException"/> when the process path is unknown; Settings shows the message.
/// </summary>
public static class LaunchAtLogin
{
    /// <summary>The autostart entry's name, as on the other platforms.</summary>
    public const string ValueName = "PopGuy";

    private const string FileName = "dinh.thi.PopGuy.desktop";
    private const string DebPath = "/usr/bin/popguy";

    /// <summary>Whether the autostart entry starts this copy of PopGuy.</summary>
    public static bool IsEnabled()
    {
        var path = EntryPath();
        var enabled = File.Exists(path) && File.ReadAllText(path) == Content(CurrentTarget());
        Probe("is-enabled", enabled);
        return enabled;
    }

    /// <summary>Writes the entry (on) or deletes it (off; nothing when there is none).</summary>
    public static void SetEnabled(bool enabled)
    {
        var path = EntryPath();
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, Content(CurrentTarget()));
            File.Move(temp, path, overwrite: true);
        }
        else
        {
            File.Delete(path); // No error when it is missing.
        }
        Probe("set", enabled);
    }

    private static string Content(string target) =>
        "[Desktop Entry]\nType=Application\nName=PopGuy\n"
        + $"Exec={DesktopExec.Quote(target)}\nIcon=dinh.thi.PopGuy\nTerminal=false\nX-GNOME-Autostart-enabled=true\n";

    private static string EntryPath()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var config = !string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", FileName);
    }

    private static string CurrentTarget()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("PopGuy's own path is unknown.");
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (AppImageTrust.IsTrusted(appImage, Environment.GetEnvironmentVariable("APPDIR"), processPath)) return appImage!;
        return File.Exists(DebPath) ? DebPath : Path.GetFullPath(processPath);
    }

    /// <summary>One line to services.jsonl (DEBUG builds only): the operation and its flag, never a path.</summary>
    [Conditional("DEBUG")]
    private static void Probe(string op, bool flag)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("services", new Dictionary<string, object?> { ["event"] = "autostart", ["op"] = op, ["ok"] = flag });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"PopGuy: autostart: probe log write failed ({e.GetType().Name})");
        }
    }
}
