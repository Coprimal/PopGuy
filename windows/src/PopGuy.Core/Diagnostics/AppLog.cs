using System.Globalization;
using System.Text;

namespace PopGuy.Core.Diagnostics;

/// <summary>
/// The diagnostics log, <c>popguy.log</c> under <see cref="AppPaths.CacheDirectory"/> (macOS: DiagnosticsLog.swift):
/// one line per event, <c>&lt;ISO 8601 local time with offset&gt; &lt;category&gt;: &lt;message&gt;</c>. Never write
/// selected text, clipboard contents, results or keys to it, only lengths, reasons and error summaries
/// (<see cref="DiagnosticsFormat.ErrorSummary"/>). Every message is flattened to one line, scrubbed
/// (<see cref="DiagnosticsFormat.Scrub"/>) and cut to <see cref="MessageLimit"/> characters before it is written. A log
/// at or over 1 MB when opened, or a line that would take it over 1 MB, first moves it to <c>popguy.old.log</c>
/// (replacing the older one); when that rotation fails, the line is dropped rather than grow the file past the cap.
/// Writes are synchronous, so the exit line lands before the process ends. Any thread; never
/// throws: a folder or file that cannot be created or written makes the call a silent no-op.
/// </summary>
public sealed class AppLog : IDisposable
{
    public const long DefaultMaxBytes = 1024 * 1024;

    /// <summary>Cap on one line's message, in characters (text elements), after scrubbing.</summary>
    public const int MessageLimit = 2_000;

    // The newline characters flattened to spaces (U+000A to U+000D, U+0085, U+2028, U+2029), as on macOS.
    private static readonly char[] NewlineCharacters = ['\n', '\v', '\f', '\r', '\u0085', '\u2028', '\u2029'];

    private readonly long _maxBytes;
    private readonly Lock _gate = new();
    /// <summary>Opened on the first write; null while closed or when it cannot be opened.</summary>
    private FileStream? _stream;
    /// <summary>Size of popguy.log in bytes while <see cref="_stream"/> is open.</summary>
    private long _bytes;
    private bool _disposed;

    /// <summary>A log in <paramref name="directory"/> (created on the first write) that rotates past <paramref name="maxBytes"/>.</summary>
    public AppLog(string directory, long maxBytes = DefaultMaxBytes)
    {
        FolderPath = directory;
        CurrentLogPath = Path.Combine(directory, "popguy.log");
        OldLogPath = Path.Combine(directory, "popguy.old.log");
        _maxBytes = maxBytes;
    }

    /// <summary>The app's log, in <see cref="AppPaths.CacheDirectory"/>.</summary>
    public static AppLog Open(AppPaths paths) => new(paths.CacheDirectory);

    public string FolderPath { get; }

    public string CurrentLogPath { get; }

    public string OldLogPath { get; }

    /// <summary>Appends one line; <paramref name="message"/> starts with its own <c>category: </c> by convention.</summary>
    public void Write(string message) => Append(Prepare(message));

    /// <summary>Appends one line; any <paramref name="category"/> character outside <c>[a-z0-9_-]</c> becomes <c>-</c>.</summary>
    public void Write(string category, string message) => Append($"{SanitizedCategory(category)}: {Prepare(message)}");

    /// <summary>
    /// Both files' text; an empty string for a missing or unreadable file. Reads alongside the open writer. Reads from
    /// disk, so callers run it off the UI thread.
    /// </summary>
    public (string Current, string Old) ReadContents()
    {
        lock (_gate)
        {
            return (Read(CurrentLogPath), Read(OldLogPath));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Close();
        }
    }

    /// <summary>
    /// One line first, then scrub: scrub rules never cross a line break, so a secret split across lines is caught once
    /// it is joined. Scrub before the final cut, so a secret straddling the cut is redacted whole; the pre-cap (4x the
    /// limit) only bounds the regex work on huge messages, and anything it drops lies past the final cut anyway.
    /// </summary>
    private static string Prepare(string message)
    {
        var oneLine = string.Join(' ', message.Split(NewlineCharacters));
        var scrubbed = DiagnosticsFormat.Scrub(PrefixTextElements(oneLine, MessageLimit * 4, out _));
        var cut = PrefixTextElements(scrubbed, MessageLimit, out var wasCut);
        return wasCut ? cut + "…" : cut;
    }

    /// <summary>The first <paramref name="count"/> text elements (user-perceived characters, as Swift counts them).</summary>
    private static string PrefixTextElements(string text, int count, out bool wasCut)
    {
        wasCut = false;
        // Fast path: never more text elements than UTF-16 units.
        if (text.Length <= count) return text;
        var index = 0;
        for (var i = 0; i < count && index < text.Length; i++)
            index += StringInfo.GetNextTextElementLength(text.AsSpan(index));
        wasCut = index < text.Length;
        return text[..index];
    }

    private static string SanitizedCategory(string category)
    {
        var builder = new StringBuilder(category.Length);
        foreach (var rune in category.EnumerateRunes())
        {
            var keep = rune.IsAscii && (char.IsAsciiLetterLower((char)rune.Value) || char.IsAsciiDigit((char)rune.Value)
                || rune.Value is '_' or '-');
            builder.Append(keep ? (char)rune.Value : '-');
        }
        return builder.ToString();
    }

    private void Append(string text)
    {
        var data = Encoding.UTF8.GetBytes($"{DiagnosticsFormat.Iso8601(DateTimeOffset.Now)} {text}\n");
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                // The file was deleted under the open stream (for example from Explorer): reopen, recreating it.
                if (_stream is not null && !File.Exists(CurrentLogPath)) Close();
                // Rotate before the write, so the newest line always lands in the fresh popguy.log. An empty file is
                // never rotated, even for an oversized line.
                if (OpenIfNeeded() is null) return;
                if (_bytes > 0 && _bytes + data.Length > _maxBytes)
                {
                    Close();
                    // A failed rotation drops this line instead of taking the file over the cap.
                    if (!MoveCurrentToOld()) return;
                }
                if (OpenIfNeeded() is not { } stream) return;
                stream.Write(data);
                stream.Flush();
                _bytes += data.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                or ArgumentException)
            {
                // Drop the stream; the next call reopens (and re-measures) the file.
                System.Diagnostics.Debug.WriteLine($"PopGuy log write failed: {e.GetType().Name}");
                Close();
            }
        }
    }

    // MARK: - Lock-held helpers

    /// <summary>
    /// Opens popguy.log for appending, creating the folder and the file when missing, and rotates first when the
    /// existing file is already at or over the cap. Shared for reading and deleting, so an export can read it and
    /// Explorer can delete it while it is open.
    /// </summary>
    private FileStream? OpenIfNeeded()
    {
        if (_stream is not null) return _stream;
        try
        {
            Directory.CreateDirectory(FolderPath);
            var file = new FileInfo(CurrentLogPath);
            // Stays closed while an over-cap file cannot be rotated: the write is skipped.
            if (file.Exists && file.Length >= _maxBytes && !MoveCurrentToOld()) return null;
            _stream = new FileStream(
                CurrentLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _bytes = _stream.Length;
            return _stream;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"PopGuy log not opened: {e.GetType().Name}");
            Close();
            return null;
        }
    }

    /// <summary>
    /// popguy.log becomes popguy.old.log, replacing the previous old file. False when popguy.log could be neither moved
    /// nor deleted: the caller then skips the write rather than grow a file it cannot rotate.
    /// </summary>
    private bool MoveCurrentToOld()
    {
        try
        {
            File.Move(CurrentLogPath, OldLogPath, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never keep growing a file that cannot be rotated.
            try
            {
                File.Delete(CurrentLogPath);
                return true;
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"PopGuy log not rotated: {inner.GetType().Name}");
                return false;
            }
        }
    }

    private void Close()
    {
        try
        {
            _stream?.Dispose();
        }
        catch (IOException)
        {
            // A failed final flush: the line is lost, the log goes on.
        }
        _stream = null;
        _bytes = 0;
    }

    private static string Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // FileNotFoundException and DirectoryNotFoundException are IOExceptions: a missing file reads as empty.
            return "";
        }
    }
}
