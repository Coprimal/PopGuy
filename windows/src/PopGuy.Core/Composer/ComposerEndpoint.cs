// The Terminal Composer's Linux endpoint: a Unix socket at $XDG_RUNTIME_DIR/popguy/composer.sock. The socket's
// directory is private to the user (created 0700) and refused when it is a symlink, owned by someone else or wider
// than 0700; a connecting peer is accepted only with the same effective uid (SO_PEERCRED). The Windows pipe is
// separate (the App's ComposerPipeServer). Ownership and type come from statx without following links: its struct
// layout is the same on every architecture, unlike stat.

using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PopGuy.Core.Composer;

public enum ComposerEndpointError
{
    NoRuntimeDirectory,
    DirectoryIsSymlink,
    NotADirectory,
    WrongOwner,
    ModeTooWide,
    Unavailable,
}

public sealed class ComposerEndpointException(ComposerEndpointError error, Exception? inner = null)
    : Exception($"Composer endpoint refused: {error}", inner)
{
    public ComposerEndpointError Error { get; } = error;
}

[SupportedOSPlatform("linux")]
public static class ComposerEndpoint
{
    private const string DirectoryName = "popguy";
    private const string SocketName = "composer.sock";
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The socket path under the XDG_RUNTIME_DIR of the environment; the directory is created and checked.</summary>
    public static string PreparePath() => PreparePath(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));

    /// <summary>The socket path under <paramref name="runtimeDir"/>; creates the private directory or validates it.</summary>
    public static string PreparePath(string? runtimeDir)
    {
        if (string.IsNullOrEmpty(runtimeDir) || !runtimeDir.StartsWith('/') || runtimeDir.Contains('\0')
            || !Directory.Exists(runtimeDir))
            throw new ComposerEndpointException(ComposerEndpointError.NoRuntimeDirectory);

        var directory = Path.Combine(runtimeDir, DirectoryName);
        try
        {
            if (Stat(directory) is null)
                Directory.CreateDirectory(directory, PrivateMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ComposerEndpointException(ComposerEndpointError.Unavailable, e);
        }

        Validate(directory);
        return Path.Combine(directory, SocketName);
    }

    /// <summary>True when the peer of the connected Unix socket runs as the same effective user.</summary>
    public static bool PeerIsSameUser(Socket socket)
    {
        try
        {
            // struct ucred { pid_t pid; uid_t uid; gid_t gid; } = 12 bytes; SOL_SOCKET = 1, SO_PEERCRED = 17.
            var credentials = new byte[12];
            return socket.GetRawSocketOption(1, 17, credentials) == 12 && BitConverter.ToUInt32(credentials, 4) == GetEuid();
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or PlatformNotSupportedException
                                      or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static void Validate(string directory)
    {
        var info = Stat(directory) ?? throw new ComposerEndpointException(ComposerEndpointError.Unavailable);
        var type = info.Mode & 0xF000;
        if (type == 0xA000) throw new ComposerEndpointException(ComposerEndpointError.DirectoryIsSymlink);
        if (type != 0x4000) throw new ComposerEndpointException(ComposerEndpointError.NotADirectory);
        if (info.Uid != GetEuid()) throw new ComposerEndpointException(ComposerEndpointError.WrongOwner);
        if ((info.Mode & 0x1FF) != 0x1C0) throw new ComposerEndpointException(ComposerEndpointError.ModeTooWide);
    }

    private readonly record struct Info(uint Mode, uint Uid);

    // statx(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, STATX_TYPE | STATX_MODE | STATX_UID); stx_uid at 20, stx_mode at 28.
    private static Info? Stat(string path)
    {
        var buffer = new byte[256];
        try
        {
            if (StatX(-100, path, 0x100, 0x1 | 0x2 | 0x8, buffer) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == 2) return null; // ENOENT
                throw new ComposerEndpointException(ComposerEndpointError.Unavailable);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new ComposerEndpointException(ComposerEndpointError.Unavailable, e);
        }
        return new Info(BitConverter.ToUInt16(buffer, 28), BitConverter.ToUInt32(buffer, 20));
    }

    [DllImport("libc.so.6", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int StatX(int dirfd, string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc.so.6", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
