using PopGuy.Linux.Core.SystemServices;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>An app for Settings → Ignore.</summary>
/// <param name="Exe">The executable's file name in lowercase ("firefox"), as the ignored apps store it.</param>
/// <param name="Path">The executable's full path, or null when it is not known (the app is not running).</param>
/// <param name="DisplayName">The .desktop entry's Name, else <paramref name="Exe"/>.</param>
public sealed record AppInfo(string Exe, string? Path, string DisplayName);

/// <summary>An icon's pixels, rows top-down; each pixel 0xAARRGGBB with straight alpha.</summary>
public sealed record AppIconPixels(int Width, int Height, uint[] Pixels);

/// <summary>
/// The apps and icons of Settings → Ignore: the running apps that have a .desktop entry, an ignored exe name resolved to
/// its running executable, and an app's PNG icon as pixels (the App makes the image). Names and icons come from the
/// installed .desktop files (<see cref="DesktopEntries"/>); an icon that is only an SVG gives null and the caller shows its
/// generic glyph. Every method may block on /proc or the disk: call them off the UI thread. Any thread. Nothing is logged.
/// </summary>
public static class AppIcons
{
    private const int MaxApps = 512;
    private const int MaxScanned = 65536;
    private const long MaxIconBytes = 2 * 1024 * 1024;
    private const int MaxIconSize = 256;
    private static readonly TimeSpan EntriesTtl = TimeSpan.FromSeconds(60);

    private static readonly Lock s_lock = new();
    private static DesktopEntries? s_entries;
    private static long s_entriesAt;

    /// <summary>
    /// The apps running as this user that have a .desktop entry, one per executable, by display name. Kernel threads,
    /// processes whose executable cannot be read, and PopGuy itself are left out; an app without an entry is left out too
    /// (there is no way to tell a background process from an app with a window without a session branch).
    /// </summary>
    public static IReadOnlyList<AppInfo> RunningApps()
    {
        if (!OperatingSystem.IsLinux()) return [];
        var entries = Entries();
        var ownExe = ExePath(Environment.ProcessId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<AppInfo> apps = [];
        foreach (var (_, comm, path) in OwnProcesses())
        {
            if (apps.Count >= MaxApps) break;
            var exe = ExeName(path, comm);
            var entry = entries.Find(exe) ?? entries.Find(comm);
            if (path == ownExe || entry is null or { NoDisplay: true } || !seen.Add(exe)) continue;
            apps.Add(new AppInfo(exe, path, entry.Name));
        }
        return [.. apps.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// An ignored exe name with its path and display name: <paramref name="knownPath"/> when that file still exists,
    /// else a running process of that executable, else no path and the exe name.
    /// </summary>
    public static AppInfo Resolve(string exe, string? knownPath = null)
    {
        var path = knownPath is not null && File.Exists(knownPath) ? knownPath : OperatingSystem.IsLinux() ? RunningPath(exe) : null;
        return new AppInfo(exe, path, OperatingSystem.IsLinux() ? Entries().Find(exe)?.Name ?? exe : exe);
    }

    /// <summary>A picked executable (Browse…): its lowercase file name and display name.</summary>
    public static AppInfo Describe(string path)
    {
        var exe = Path.GetFileName(path).ToLowerInvariant();
        return new AppInfo(exe, path, OperatingSystem.IsLinux() ? Entries().Find(exe)?.Name ?? exe : exe);
    }

    /// <summary>
    /// The app's icon: the Icon of its .desktop entry as a PNG (an absolute path, or a name in the hicolor theme or
    /// /usr/share/pixmaps; the largest size up to 256 px, else the smallest larger). Null when it has no entry, no PNG
    /// icon, or the file is not a plain 8-bit RGB or RGBA PNG.
    /// </summary>
    public static AppIconPixels? Load(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(path)) return null;
        try
        {
            var exe = Path.GetFileName(path).ToLowerInvariant();
            if (Entries().Find(exe)?.Icon is not { } icon || FindIconFile(icon) is not { } file) return null;
            if (new FileInfo(file).Length is <= 0 or > MaxIconBytes) return null;
            return NotifyIconPixels.TryDecodePng(File.ReadAllBytes(file), out var width, out var height, out var pixels)
                ? new AppIconPixels(width, height, pixels)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static DesktopEntries Entries()
    {
        lock (s_lock)
        {
            if (s_entries is null || Environment.TickCount64 - s_entriesAt > EntriesTtl.TotalMilliseconds)
            {
                s_entries = DesktopEntries.Load(DesktopEntries.DefaultDirectories(Environment.GetEnvironmentVariable, Home()));
                s_entriesAt = Environment.TickCount64;
            }
            return s_entries;
        }
    }

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The lowercase file name of the executable, else the process's comm name.</summary>
    private static string ExeName(string path, string comm) => (Path.GetFileName(path) is { Length: > 0 } file ? file : comm).ToLowerInvariant();

    /// <summary>The path of a running process of this user with the executable name <paramref name="exe"/>; null when none.</summary>
    private static string? RunningPath(string exe)
    {
        foreach (var (_, comm, path) in OwnProcesses())
        {
            if (ExeName(path, comm) == exe.ToLowerInvariant()) return path;
        }
        return null;
    }

    /// <summary>
    /// This user's processes with a readable executable (kernel threads have none): pid, comm and the executable's path.
    /// At most 512 are returned (checked by the callers' own limits) from a bounded scan of /proc.
    /// </summary>
    private static IEnumerable<(int Pid, string Comm, string Path)> OwnProcesses()
    {
        var scanned = 0;
        var returned = 0;
        string[] directories;
        try
        {
            directories = Directory.GetDirectories("/proc");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var directory in directories)
        {
            if (++scanned > MaxScanned || returned >= MaxApps * 8) yield break;
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid <= 1 || pid == Environment.ProcessId) continue;
            if (!PathStat.Lstat(directory).OwnedByCurrentUser || ExePath(pid) is not { } exe) continue;
            string comm;
            try
            {
                comm = File.ReadAllText(Path.Combine(directory, "comm")).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            returned++;
            yield return (pid, comm, exe);
        }
    }

    /// <summary>The executable of <paramref name="pid"/> from its /proc link, without a "(deleted)" suffix; null when unreadable.</summary>
    private static string? ExePath(int pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
            if (string.IsNullOrEmpty(target)) return null;
            return target.EndsWith(" (deleted)", StringComparison.Ordinal) ? target[..^" (deleted)".Length] : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The PNG file for an Icon value, or null (a name with no PNG, an SVG-only icon).</summary>
    private static string? FindIconFile(string icon)
    {
        if (Path.IsPathRooted(icon)) return icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(icon) ? icon : null;
        if (icon.Length > 128 || icon.Contains('/') || icon.Contains('\0')) return null;
        var roots = IconRoots();
        string? best = null;
        var bestSize = 0;
        foreach (var root in roots)
        {
            var hicolor = Path.Combine(root, "hicolor");
            IEnumerable<string> sizeDirs;
            try
            {
                if (!Directory.Exists(hicolor)) continue;
                sizeDirs = Directory.EnumerateDirectories(hicolor);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var sizeDir in sizeDirs)
            {
                if (SizeOf(Path.GetFileName(sizeDir)) is not { } size) continue;
                var file = Path.Combine(sizeDir, "apps", icon + ".png");
                if (IsBetter(size, bestSize) && File.Exists(file))
                {
                    best = file;
                    bestSize = size;
                }
            }
        }
        if (best is not null) return best;
        foreach (var root in PixmapRoots())
        {
            var file = Path.Combine(root, icon + ".png");
            if (File.Exists(file)) return file;
        }
        return null;
    }

    /// <summary>"48x48" is 48; "scalable" and "48x48@2" are not sizes taken.</summary>
    private static int? SizeOf(string directoryName)
    {
        var parts = directoryName.Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && w == h && w > 0 ? w : null;
    }

    /// <summary>Whether <paramref name="size"/> beats <paramref name="current"/> (0 = none yet): the largest up to 256, else the smallest above.</summary>
    internal static bool IsBetter(int size, int current) => current == 0
        || (size <= MaxIconSize ? current > MaxIconSize || size > current : current > MaxIconSize && size < current);

    private static IEnumerable<string> IconRoots()
    {
        var home = Home();
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h && Path.IsPathRooted(h) ? h : Path.Combine(home, ".local", "share");
        yield return Path.Combine(dataHome, "icons");
        yield return Path.Combine(home, ".icons");
        var dataDirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share";
        foreach (var dir in dataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries).Where(Path.IsPathRooted)) yield return Path.Combine(dir, "icons");
        yield return "/var/lib/flatpak/exports/share/icons";
        yield return Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "icons");
    }

    private static IEnumerable<string> PixmapRoots() => ["/usr/share/pixmaps"];
}
