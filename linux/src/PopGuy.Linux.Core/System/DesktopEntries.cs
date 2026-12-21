using System.Text;

namespace PopGuy.Linux.Core.SystemServices;

/// <summary>One application's .desktop file (Desktop Entry Specification), the fields PopGuy needs.</summary>
/// <param name="FileId">The file name without ".desktop" (for example "org.mozilla.firefox").</param>
/// <param name="Name">The unlocalized Name.</param>
/// <param name="Icon">The Icon value: an absolute path or an icon theme name; null when none.</param>
/// <param name="StartupWmClass">The StartupWMClass value; null when none.</param>
/// <param name="ExecProgram">The program of Exec: field codes, quotes and "env VAR=value" prefixes removed; null when none.</param>
/// <param name="NoDisplay">NoDisplay=true: the entry is not for menus (a helper), but still names its program.</param>
public sealed record DesktopEntry(
    string FileId, string Name, string? Icon, string? StartupWmClass, string? ExecProgram, bool NoDisplay);

/// <summary>
/// The installed applications' .desktop files and the lookup from a process or window to its entry. Pure apart from
/// reading the given directories; every unreadable or malformed file is skipped, never thrown. An application's files are
/// untrusted data: only the [Desktop Entry] group is read, each file is capped at <see cref="MaxFileBytes"/> and the
/// number of files at <see cref="MaxFiles"/>.
/// </summary>
public sealed class DesktopEntries
{
    /// <summary>A .desktop file is read up to this many bytes.</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>At most this many .desktop files are read in all.</summary>
    public const int MaxFiles = 4096;

    private readonly List<DesktopEntry> _entries;

    private DesktopEntries(List<DesktopEntry> entries) => _entries = entries;

    /// <summary>The entries, the directories' order first; a file id seen in an earlier directory hides the later ones.</summary>
    public IReadOnlyList<DesktopEntry> All => _entries;

    /// <summary>
    /// The application directories, highest priority first: $XDG_DATA_HOME/applications (default ~/.local/share), each
    /// of $XDG_DATA_DIRS/applications (default /usr/local/share:/usr/share), then the Flatpak and Snap export directories.
    /// </summary>
    public static IReadOnlyList<string> DefaultDirectories(Func<string, string?> environment, string home)
    {
        var dataHome = environment("XDG_DATA_HOME") is { Length: > 0 } h && Path.IsPathRooted(h) ? h : Path.Combine(home, ".local", "share");
        var dataDirs = environment("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share";
        List<string> directories = [Path.Combine(dataHome, "applications")];
        directories.AddRange(dataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathRooted).Select(p => Path.Combine(p, "applications")));
        directories.Add("/var/lib/flatpak/exports/share/applications");
        directories.Add(Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "applications"));
        directories.Add("/var/lib/snapd/desktop/applications");
        return [.. directories.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Reads the .desktop files directly inside <paramref name="directories"/> (highest priority first).</summary>
    public static DesktopEntries Load(IEnumerable<string> directories)
    {
        List<DesktopEntry> entries = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        var files = 0;
        foreach (var directory in directories)
        {
            IEnumerable<string> paths;
            try
            {
                if (!Directory.Exists(directory)) continue;
                paths = Directory.EnumerateFiles(directory, "*.desktop").OrderBy(p => p, StringComparer.Ordinal).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var path in paths)
            {
                if (++files > MaxFiles) return new DesktopEntries(entries);
                var id = Path.GetFileNameWithoutExtension(path);
                if (!seen.Add(id)) continue;
                var content = ReadCapped(path);
                if (content is not null && Parse(id, content) is { } entry) entries.Add(entry);
            }
        }
        return new DesktopEntries(entries);
    }

    /// <summary>
    /// The entry for a process executable name or a WM_CLASS: the StartupWMClass (case-insensitive), else the Exec
    /// program's base name, else the file id (also its last dot segment: "org.mozilla.firefox" is "firefox"), else an entry
    /// whose Exec program is the executable's name up to a dash ("gnome-terminal" for "gnome-terminal-server"). Null when none.
    /// </summary>
    public DesktopEntry? Find(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        var key = Path.GetFileName(name);
        return _entries.FirstOrDefault(e => string.Equals(e.StartupWmClass, name, StringComparison.OrdinalIgnoreCase))
            ?? _entries.FirstOrDefault(e => e.ExecProgram is { } p && string.Equals(Path.GetFileName(p), key, StringComparison.OrdinalIgnoreCase))
            ?? _entries.FirstOrDefault(e => string.Equals(e.FileId, key, StringComparison.OrdinalIgnoreCase))
            ?? _entries.FirstOrDefault(e => e.FileId.EndsWith("." + key, StringComparison.OrdinalIgnoreCase))
            // A server process of the app the entry launches: Exec=gnome-terminal runs gnome-terminal-server.
            ?? _entries.FirstOrDefault(e => e.ExecProgram is { } p && Path.GetFileName(p) is { Length: >= 4 } program
                && key.StartsWith(program + "-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The entry of one file's <paramref name="content"/>; null when it is not an application (Type is not Application),
    /// is Hidden, has no Name, or is malformed. Only the [Desktop Entry] group is read; localized keys (Name[de]) are ignored.
    /// </summary>
    public static DesktopEntry? Parse(string fileId, string content)
    {
        try
        {
            Dictionary<string, string> keys = new(StringComparer.Ordinal);
            var inGroup = false;
            foreach (var raw in content.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[')
                {
                    if (inGroup) break;
                    inGroup = line == "[Desktop Entry]";
                    continue;
                }
                if (!inGroup) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].TrimEnd();
                // A localized key has a "[" in it; the first value of a key wins.
                if (key.Contains('[')) continue;
                keys.TryAdd(key, Unescape(line[(eq + 1)..].TrimStart()));
            }
            if (!keys.TryGetValue("Type", out var type) || type != "Application") return null;
            if (keys.TryGetValue("Hidden", out var hidden) && hidden == "true") return null;
            if (!keys.TryGetValue("Name", out var name) || name.Length == 0) return null;
            return new DesktopEntry(fileId, name, NullIfEmpty(keys, "Icon"), NullIfEmpty(keys, "StartupWMClass"),
                keys.TryGetValue("Exec", out var exec) ? ExecProgram(exec) : null,
                keys.TryGetValue("NoDisplay", out var noDisplay) && noDisplay == "true");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The program of an Exec value: skips "env", "VAR=value" words and options after it, and handles double quotes.</summary>
    internal static string? ExecProgram(string exec)
    {
        var words = SplitWords(exec);
        var i = 0;
        if (i < words.Count && Path.GetFileName(words[i]) == "env")
        {
            i++;
            while (i < words.Count && (words[i].StartsWith('-') || words[i].Contains('='))) i++;
        }
        while (i < words.Count && words[i].Contains('=') && !words[i].StartsWith('/')) i++;
        return i < words.Count && words[i].Length > 0 && !words[i].StartsWith('%') ? words[i] : null;
    }

    private static List<string> SplitWords(string exec)
    {
        List<string> words = [];
        StringBuilder word = new();
        var quoted = false;
        var started = false;
        for (var i = 0; i < exec.Length && words.Count < 16; i++)
        {
            var c = exec[i];
            if (quoted)
            {
                if (c == '"') quoted = false;
                else if (c == '\\' && i + 1 < exec.Length) word.Append(exec[++i]);
                else word.Append(c);
            }
            else if (c == '"')
            {
                quoted = true;
                started = true;
            }
            else if (c is ' ' or '\t')
            {
                if (started) words.Add(word.ToString());
                word.Clear();
                started = false;
            }
            else
            {
                word.Append(c);
                started = true;
            }
        }
        if (started) words.Add(word.ToString());
        return words;
    }

    /// <summary>The Desktop Entry string escapes: \s space, \n, \t, \r, \\ ; any other backslash stays as written.</summary>
    internal static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        StringBuilder sb = new(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 >= value.Length)
            {
                sb.Append(value[i]);
                continue;
            }
            switch (value[i + 1])
            {
                case 's': sb.Append(' '); i++; break;
                case 'n': sb.Append('\n'); i++; break;
                case 't': sb.Append('\t'); i++; break;
                case 'r': sb.Append('\r'); i++; break;
                case '\\': sb.Append('\\'); i++; break;
                default: sb.Append('\\'); break;
            }
        }
        return sb.ToString();
    }

    private static string? NullIfEmpty(Dictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>The file's first <see cref="MaxFileBytes"/> bytes as UTF-8; null when it cannot be read.</summary>
    private static string? ReadCapped(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[MaxFileBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
