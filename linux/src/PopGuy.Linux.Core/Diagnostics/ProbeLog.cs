using System.Text.Json;

namespace PopGuy.Linux.Core.Diagnostics;

/// <summary>
/// Debug-only probe log: one JSON line per call in Probes/&lt;area&gt;-&lt;yyyyMMdd&gt;.jsonl under the data directory
/// (~/.config/PopGuy by default). Callers use it only under #if DEBUG and pass lengths, ids and booleans, never
/// text, keys or URLs. It logs nothing by itself.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public static class ProbeLog
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode CreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly object Gate = new();

    /// <summary>Appends one JSON line with <paramref name="fields"/> and a UTC timestamp to the area's file of today.</summary>
    public static void Write(string area, IReadOnlyDictionary<string, object?> fields)
    {
        var directory = Path.Combine(PopGuy.Core.AppPaths.Resolve().DataDirectory, "Probes");
        var line = JsonSerializer.Serialize(
            new Dictionary<string, object?>(fields) { ["ts"] = DateTime.UtcNow.ToString("O") });
        var path = Path.Combine(directory, $"{area}-{DateTime.UtcNow:yyyyMMdd}.jsonl");

        lock (Gate)
        {
            Directory.CreateDirectory(directory, DirectoryMode);
            using var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite,
                UnixCreateMode = CreateMode,
            });
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
        }
    }
}
