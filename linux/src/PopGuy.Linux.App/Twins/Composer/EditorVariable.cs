using System.Runtime.Versioning;
using System.Text;
using PopGuy.Core.Composer;
using PopGuy.Linux.Core.Composer;

namespace PopGuy.Composer;

/// <summary>
/// Linux twin of windows/src/PopGuy.App/Composer/EditorVariable.cs (HKCU\Environment: Windows-only). Same public API. The
/// user's editor variable is a marked block (<see cref="ShellRcBlock"/>, the macOS ShellSetup semantics) that exports
/// VISUAL as the absolute path of the popguy-edit command, resolved when the block is written and quoted by
/// <see cref="ShellQuote"/> (never "~" or "$HOME"), in ~/.bashrc and ~/.zshrc (the ones that exist; ~/.profile when
/// neither does). Status reads the block back from the rc files; without one, a VISUAL of the running environment that is
/// not popguy-edit reads as another editor's (replaced only with <c>overwrite</c>, never removed). Only the block is ever
/// written or deleted. Rc files are written atomically, keep their mode, and a symlinked rc stays a symlink (its target is
/// rewritten). File contents are never logged.
/// </summary>
internal static class EditorVariable
{
    private const string ExportPrefix = "export " + EditorVariablePolicy.Name + "=";
    private const UnixFileMode NewFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode PermissionBits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The block's value when an rc file has one, else another editor's VISUAL from the environment; NotSet also when the files cannot be read.</summary>
    public static EditorVariableStatus Status
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return EditorVariablePolicy.Classify(null);
            try
            {
                foreach (var file in ExistingFiles())
                    if (ShellRcBlock.Body(ReadText(file)) is { } body) return new(EditorVariableKind.Ours, ExportedValue(body));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                return EditorVariablePolicy.Classify(null);
            }
            var inherited = Environment.GetEnvironmentVariable(EditorVariablePolicy.Name);
            return !string.IsNullOrWhiteSpace(inherited) && Path.GetFileName(inherited.Trim()) != EditorVariablePolicy.Value
                ? new(EditorVariableKind.Other, inherited)
                : EditorVariablePolicy.Classify(null);
        }
    }

    /// <summary>Writes the block. False when refused (another editor's, no overwrite; an unterminated block) or failed.</summary>
    public static bool Set(bool overwrite = false)
    {
        if (!OperatingSystem.IsLinux() || !EditorVariablePolicy.MaySet(Status, overwrite)) return false;
        try
        {
            var body = ExportPrefix + ShellQuote.Quote(CommandInstaller.WrapperPath);
            var files = ExistingFiles();
            if (files.Count == 0) files = [ProfilePath()];
            var updates = files
                .Select(file => (File: file, Text: ShellRcBlock.Insert(File.Exists(file) ? ReadText(file) : "", body)))
                .ToList();
            foreach (var (file, text) in updates) Write(file, text);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException
                                      or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Deletes the block only when it is ours. False when refused (none, or unterminated) or failed.</summary>
    public static bool Remove()
    {
        if (!OperatingSystem.IsLinux() || Status.Kind != EditorVariableKind.Ours) return false;
        try
        {
            var updates = ExistingFiles()
                .Select(file => (File: file, Old: ReadText(file)))
                .Where(entry => ShellRcBlock.Status(entry.Old) != ShellRcBlockStatus.Absent)
                .Select(entry => (entry.File, Text: ShellRcBlock.Remove(entry.Old)))
                .ToList();
            foreach (var (file, text) in updates)
            {
                // An empty file left behind would still hide the next login file (~/.bash_profile hides ~/.profile); a symlink is the user's own setup.
                if (string.IsNullOrWhiteSpace(text) && new FileInfo(file).LinkTarget is null) File.Delete(file);
                else Write(file, text);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or FormatException)
        {
            return false;
        }
    }

    private static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string ProfilePath() => Path.Combine(HomeDirectory, ".profile");

    /// <summary>The rc files PopGuy manages that exist (a dangling symlink does not).</summary>
    private static List<string> ExistingFiles() =>
        new[] { ".bashrc", ".zshrc", ".profile" }.Select(name => Path.Combine(HomeDirectory, name)).Where(File.Exists).ToList();

    private static string ReadText(string path) => StrictUtf8.GetString(File.ReadAllBytes(path));

    /// <summary>The value of the block's export line, unquoted; the body text itself when it is not our shape.</summary>
    private static string ExportedValue(string body)
    {
        var line = body.Trim();
        if (!line.StartsWith(ExportPrefix, StringComparison.Ordinal)) return line;
        var value = line[ExportPrefix.Length..];
        return value.Length >= 2 && value[0] == '\'' && value[^1] == '\''
            ? value[1..^1].Replace("'\\''", "'", StringComparison.Ordinal)
            : value;
    }

    /// <summary>Atomic write to the real file behind a symlink (the link is kept), with the file's own mode (0644 for a new file).</summary>
    [SupportedOSPlatform("linux")]
    private static void Write(string path, string text)
    {
        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        var mode = File.Exists(target) ? File.GetUnixFileMode(target) & PermissionBits : NewFileMode;
        AtomicFile.WriteAllText(target, text, mode);
    }
}
