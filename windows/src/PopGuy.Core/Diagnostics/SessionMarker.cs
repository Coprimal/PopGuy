using System.Globalization;

namespace PopGuy.Core.Diagnostics;

/// <summary>
/// The abnormal-exit marker (macOS: SessionMarker.swift): <c>session.running</c> in <see cref="AppPaths.CacheDirectory"/>
/// holds the start time of the running session. It is written at launch and deleted on a normal exit, so a marker
/// found at the next launch means the previous run crashed, was killed or ended with the Windows session. Never throws.
/// </summary>
public sealed class SessionMarker(string filePath)
{
    public const string FileName = "session.running";

    /// <summary>The app's marker, in <see cref="AppPaths.CacheDirectory"/>.</summary>
    public SessionMarker(AppPaths paths) : this(Path.Combine(paths.CacheDirectory, FileName))
    {
    }

    public string FilePath { get; } = filePath;

    /// <summary>
    /// Returns the previous run's start time when its marker was left behind (null after a clean exit), then records
    /// <paramref name="now"/> as this run's start time. A marker whose text cannot be read or parsed still counts as
    /// left behind: its last-write time is returned instead, or <see cref="DateTimeOffset.MinValue"/> when even that
    /// is unavailable (start time unknown).
    /// </summary>
    public DateTimeOffset? Begin(DateTimeOffset now)
    {
        var previous = LeftBehindStart();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, DiagnosticsFormat.Iso8601(now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"PopGuy session marker not written: {e.GetType().Name}");
        }
        return previous;
    }

    /// <summary>Deletes the marker (normal exit).</summary>
    public void End()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"PopGuy session marker not removed: {e.GetType().Name}");
        }
    }

    private DateTimeOffset? LeftBehindStart()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            var text = File.ReadAllText(FilePath).Trim();
            if (DateTimeOffset.TryParseExact(
                    text, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
                return start;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Unreadable: fall back to the file's time below.
        }
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(FilePath), TimeSpan.Zero);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}
