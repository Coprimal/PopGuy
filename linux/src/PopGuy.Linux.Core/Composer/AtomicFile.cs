using System.Runtime.Versioning;
using System.Text;

namespace PopGuy.Linux.Core.Composer;

/// <summary>
/// Writes a file all at once: the text goes to a temp file in the same folder, created with the final mode (the mode is
/// set again explicitly, so the umask cannot narrow it), then the temp file is renamed over the destination. A rename
/// replaces a symlink at the destination instead of following it. The temp file is removed when anything fails.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public static class AtomicFile
{
    public static void WriteAllText(string path, string text, UnixFileMode mode)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("The path has no folder.", nameof(path));
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.popguy-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = mode,
            }))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.SetUnixFileMode(temp, mode);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
