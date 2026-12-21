using System.Runtime.Versioning;
using PopGuy.Linux.Core.Composer;
using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Composer;

internal enum CommandInstallStatus
{
    NotInstalled,
    Installed,
}

/// <summary>
/// Linux twin of windows/src/PopGuy.App/Composer/CommandInstaller.cs (user PATH in the registry: Windows-only). Same public
/// API. <c>popguy-edit</c> is a launcher script, never a copy of the program. Three cases: an AppImage (trusted by
/// <see cref="AppImageTrust"/>) gets <c>~/.local/bin/popguy-edit</c> running the AppImage with <c>--popguy-edit</c>,
/// rewritten at every start (<see cref="RefreshIfInstalled"/>) because the AppImage may have moved; the .deb (the app's
/// folder is /usr/lib/popguy) ships <c>/usr/bin/popguy-edit</c>, so there is nothing to install; any other run (a plain
/// publish folder) gets a script running the popguy-edit published beside the app. The script never holds a variable: the
/// path is resolved when it is written and embedded through <see cref="ShellQuote"/>. It is written atomically with mode
/// 0755. Only a script of this exact shape is ever replaced or deleted, and a symlink owned by someone else, at the
/// destination or as <c>~/.local/bin</c>, is refused.
/// </summary>
internal static class CommandInstaller
{
    private const string DebAppDirectory = "/usr/lib/popguy";
    private const string DebCommand = "/usr/bin/popguy-edit";
    private const string CommandName = "popguy-edit";
    private const string ScriptStart = "#!/bin/sh\nexec '";
    private const string ScriptEnd = " \"$@\"\n";
    private const int MaxScriptBytes = 8192;

    private const UnixFileMode ScriptMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The folder with popguy-edit: /usr/bin for the .deb, else the user's ~/.local/bin.</summary>
    public static string Entry { get; } = Path.GetDirectoryName(WrapperPath)!;

    /// <summary>The absolute path of the popguy-edit command for this install, resolved now (never "~" or "$HOME").</summary>
    internal static string WrapperPath => IsDeb ? DebCommand : Path.Combine(UserBin, CommandName);

    private static string UserBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

    /// <summary>The .deb's command: the package owns it, so the page offers no Remove (Linux-only; read by the shared page under HAS_UNO).</summary>
    internal static bool ManagedByPackage => OperatingSystem.IsLinux() && IsDeb;

    private static bool IsDeb =>
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) == DebAppDirectory && File.Exists(DebCommand);

    /// <summary>Installed when the command is there: the .deb's file, or our script in ~/.local/bin.</summary>
    public static CommandInstallStatus Status =>
        OperatingSystem.IsLinux() && (IsDeb || IsOurScript(WrapperPath))
            ? CommandInstallStatus.Installed
            : CommandInstallStatus.NotInstalled;

    /// <summary>Writes the script (the .deb: nothing to write). True when the command is there afterwards.</summary>
    public static bool Install()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (IsDeb) return true;
        try
        {
            var script = Script();
            if (script is null || !PrepareUserBin()) return false;
            var destination = Path.Combine(UserBin, CommandName);
            var state = PathStat.Lstat(destination);
            var replaceable = state.Kind == PathKind.Missing
                || state.Kind == PathKind.Symlink && state.OwnedByCurrentUser
                || IsOurScript(destination);
            if (!replaceable) return false;
            AtomicFile.WriteAllText(destination, script, ScriptMode);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Rewrites our script when it is installed (its AppImage may have moved); anything else is left alone.</summary>
    internal static void RefreshIfInstalled()
    {
        if (OperatingSystem.IsLinux() && !IsDeb && IsOurScript(WrapperPath)) Install();
    }

    /// <summary>Deletes our script only. True when it is gone afterwards; false for the .deb's file (the package owns it) and for any other file.</summary>
    public static bool Remove()
    {
        if (!OperatingSystem.IsLinux() || IsDeb) return false;
        try
        {
            var destination = WrapperPath;
            var state = PathStat.Lstat(destination);
            if (state.Kind == PathKind.Missing) return true;
            if (!IsOurScript(destination)) return false;
            File.Delete(destination);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Tells other processes that the user environment changed: new shells read their rc files, so nothing to tell.</summary>
    internal static void BroadcastEnvironmentChange()
    {
    }

    /// <summary>The script's text for this run, or null when none can be built (an untrusted AppImage, no popguy-edit beside the app).</summary>
    private static string? Script()
    {
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (AppImageTrust.IsTrusted(appImage, Environment.GetEnvironmentVariable("APPDIR"), Environment.ProcessPath))
            return "#!/bin/sh\nexec " + ShellQuote.Quote(appImage!) + " --popguy-edit \"$@\"\n";
        var beside = Path.Combine(AppContext.BaseDirectory, CommandName);
        return File.Exists(beside) ? "#!/bin/sh\nexec " + ShellQuote.Quote(beside) + ScriptEnd : null;
    }

    /// <summary>~/.local/bin exists as a folder of ours (a symlink to one is fine when we own the link); created 0700 when missing.</summary>
    [SupportedOSPlatform("linux")]
    private static bool PrepareUserBin()
    {
        var directory = UserBin;
        var state = PathStat.Lstat(directory);
        switch (state.Kind)
        {
            case PathKind.Missing:
                Directory.CreateDirectory(directory, PrivateDirectoryMode);
                return true;
            case PathKind.Directory:
                return state.OwnedByCurrentUser;
            case PathKind.Symlink:
                return state.OwnedByCurrentUser && Directory.Exists(directory);
            default:
                return false;
        }
    }

    /// <summary>A regular file of ours (not a symlink, owned by this user) with the exact shape of the script.</summary>
    private static bool IsOurScript(string path)
    {
        var state = PathStat.Lstat(path);
        if (state.Kind != PathKind.File || !state.OwnedByCurrentUser) return false;
        try
        {
            if (new FileInfo(path).Length > MaxScriptBytes) return false;
            var text = File.ReadAllText(path);
            return text.StartsWith(ScriptStart, StringComparison.Ordinal) && text.EndsWith(ScriptEnd, StringComparison.Ordinal)
                && text.Count(c => c == '\n') == 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
