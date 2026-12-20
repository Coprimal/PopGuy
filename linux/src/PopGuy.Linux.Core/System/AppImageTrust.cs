using System.Runtime.InteropServices;

namespace PopGuy.Linux.Core.SystemServices;

/// <summary>
/// The one rule for trusting <c>$APPIMAGE</c> (the env var names a file the app later writes into a .desktop file or
/// re-executes): the running binary is under <c>$APPDIR</c> (the AppImage runtime sets both, so a forged
/// <c>$APPIMAGE</c> in an ordinary run fails here) and the named file is a regular file the user owns (not a symlink,
/// not another user's file).
/// </summary>
public static class AppImageTrust
{
    public static bool IsTrusted(string? appImage, string? appDir, string? processPath) =>
        IsUnderAppDir(processPath, appDir) && !string.IsNullOrEmpty(appImage) && IsOwnedRegularFile(appImage);

    /// <summary>Pure path rule, any OS: <paramref name="path"/> is strictly inside <paramref name="appDir"/> once both are
    /// absolute and normalized (".." resolved); a sibling that shares only a name prefix is outside.</summary>
    public static bool IsUnderAppDir(string? path, string? appDir)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(appDir)) return false;
        if (path[0] != '/' || appDir[0] != '/') return false;
        var dir = Path.GetFullPath(appDir).TrimEnd('/');
        if (dir.Length == 0) return false; // "/" would make everything inside.
        return Path.GetFullPath(path).StartsWith(dir + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// A regular file (not a symlink) whose owner is this process's effective user. Linux only: false elsewhere. Reads
    /// the kernel's fixed struct statx through a 256-byte buffer: stx_mask u32 at 0, stx_uid u32 at 20, stx_mode u16 at
    /// 28, so no struct layout is declared here.
    /// </summary>
    public static bool IsOwnedRegularFile(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(path)) return false;
        const int atFdCwd = -100;
        const int atSymlinkNoFollow = 0x100;
        const uint statxType = 0x1, statxMode = 0x2, statxUid = 0x8;
        const uint wanted = statxType | statxMode | statxUid;
        var buffer = new byte[256];
        try
        {
            if (Statx(atFdCwd, path, atSymlinkNoFollow, wanted, buffer) != 0) return false;
            if ((BitConverter.ToUInt32(buffer, 0) & wanted) != wanted) return false;
            var uid = BitConverter.ToUInt32(buffer, 20);
            var mode = BitConverter.ToUInt16(buffer, 28);
            return (mode & 0xF000) == 0x8000 && uid == Geteuid();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buf);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint Geteuid();
}
