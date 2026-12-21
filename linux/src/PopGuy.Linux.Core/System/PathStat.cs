using System.Runtime.InteropServices;

namespace PopGuy.Linux.Core.SystemServices;

public enum PathKind
{
    /// <summary>Nothing is at the path (ENOENT).</summary>
    Missing,
    Socket,
    Directory,
    File,
    Symlink,
    /// <summary>Another file type, or the path could not be examined (not Linux, a permission or I/O error).</summary>
    Other,
}

/// <summary>What is at a path, and whether this process's effective user owns it.</summary>
public readonly record struct PathState(PathKind Kind, bool OwnedByCurrentUser);

/// <summary>
/// Type and owner of a path without following a final symlink (statx with AT_SYMLINK_NOFOLLOW), so a link is reported as a
/// link. Linux only; elsewhere every path is <see cref="PathKind.Other"/>. Reads the kernel's fixed struct statx through a
/// 256-byte buffer, as <see cref="AppImageTrust"/> does: stx_mask u32 at 0, stx_uid u32 at 20, stx_mode u16 at 28.
/// </summary>
public static class PathStat
{
    public static PathState Lstat(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(path) || path.Contains('\0'))
            return new(PathKind.Other, false);
        const int atFdCwd = -100;
        const int atSymlinkNoFollow = 0x100;
        const uint wanted = 0x2 | 0x8; // STATX_MODE | STATX_UID
        const int enoent = 2;
        var buffer = new byte[256];
        try
        {
            if (Statx(atFdCwd, path, atSymlinkNoFollow, wanted, buffer) != 0)
                return new(Marshal.GetLastPInvokeError() == enoent ? PathKind.Missing : PathKind.Other, false);
            if ((BitConverter.ToUInt32(buffer, 0) & wanted) != wanted) return new(PathKind.Other, false);
            var uid = BitConverter.ToUInt32(buffer, 20);
            var kind = (BitConverter.ToUInt16(buffer, 28) & 0xF000) switch
            {
                0xC000 => PathKind.Socket,
                0x4000 => PathKind.Directory,
                0x8000 => PathKind.File,
                0xA000 => PathKind.Symlink,
                _ => PathKind.Other,
            };
            return new(kind, uid == Geteuid());
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return new(PathKind.Other, false);
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buf);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint Geteuid();
}
