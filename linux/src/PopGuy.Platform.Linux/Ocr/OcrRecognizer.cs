using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Linux.Core.Ocr;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Ocr;

/// <summary>Why <see cref="OcrRecognizer"/> could not read a bitmap.</summary>
public enum OcrFailure
{
    /// <summary>No tesseract binary, or no installed language.</summary>
    NoLanguage,

    /// <summary>The engine failed, timed out or printed too much.</summary>
    Failed,
}

/// <summary>
/// A recognition result: <see cref="Text"/> (empty when the region has no text, which the caller reports), or a
/// <see cref="Failure"/> with a user-facing <see cref="Message"/>.
/// </summary>
public sealed record OcrOutcome(string Text, OcrFailure? Failure = null, string? Message = null)
{
    public bool Succeeded => Failure is null;
}

/// <summary>
/// Text recognition on a captured region through the tesseract command line (spike 2.5: crash and timeout isolation, a
/// plain TESSDATA_PREFIX). The bitmap goes in as a PNG on stdin, the TSV comes back on stdout. Expected failures come
/// back as an <see cref="OcrOutcome"/>, never thrown. UNTRUSTED DATA: the recognized text is never logged or put in an error.
/// </summary>
public static class OcrRecognizer
{
    internal const string NoLanguageMessage =
        "No OCR language is installed. Install Tesseract with a language pack (for example the tesseract-ocr and tesseract-ocr-eng packages).";

    internal const string FailedMessage = "Text recognition failed.";

    private static readonly TimeSpan RecognizeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);
    private const int MaxOutputChars = 8 * 1024 * 1024;

    private static readonly Lazy<Task<string[]>> Languages = new(() => Task.Run(ListLanguages));

#if DEBUG
    /// <summary>DEBUG probe hook: raised with each finished outcome and its wall time in ms (the --probe-ocr-expect harness).</summary>
    public static event Action<OcrOutcome, long>? ProbeCompleted;
#endif

    /// <summary>Recognizes the text of <paramref name="bitmap"/> off the calling thread, lines joined by "\n", trimmed. The caller still owns the bitmap.</summary>
    public static Task<OcrOutcome> RecognizeAsync(SoftwareBitmap bitmap) => Task.Run(() => RecognizeOffThreadAsync(bitmap));

    private static async Task<OcrOutcome> RecognizeOffThreadAsync(SoftwareBitmap bitmap)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = await RunAsync(bitmap);
        var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
#if DEBUG
        try
        {
            if (OperatingSystem.IsLinux())
                ProbeLog.Write("media", new Dictionary<string, object?> { ["event"] = "ocr-run", ["ms"] = ms, ["ok"] = outcome.Succeeded });
            ProbeCompleted?.Invoke(outcome, ms);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
#endif
        return outcome;
    }

    private static async Task<OcrOutcome> RunAsync(SoftwareBitmap bitmap)
    {
        if (!OperatingSystem.IsLinux()) return new("", OcrFailure.Failed, FailedMessage);
        var binary = FindBinary();
        if (binary is null) return new("", OcrFailure.NoLanguage, NoLanguageMessage);
        try
        {
            var installed = await Languages.Value;
            var language = ChooseLanguage(installed);
            if (language is null) return new("", OcrFailure.NoLanguage, NoLanguageMessage);
            var png = EncodePng(bitmap);
            if (png is null) return new("", OcrFailure.Failed, FailedMessage);
            var run = await RunProcessAsync(binary, ["stdin", "stdout", "-l", language, "tsv"], png, RecognizeTimeout);
            if (run is not { ExitCode: 0 }) return new("", OcrFailure.Failed, FailedMessage);
            return new(TesseractTsv.Parse(run.Output));
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or OutOfMemoryException)
        {
            return new("", OcrFailure.Failed, FailedMessage);
        }
    }

    // ---- binary, environment and languages ----

    private static string? AppDir()
    {
        var dir = Environment.GetEnvironmentVariable("APPDIR");
        return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "usr/bin/tesseract")) ? dir : null;
    }

    /// <summary>The bundled binary inside an AppImage, else the system one; null when neither exists.</summary>
    private static string? FindBinary()
    {
        if (AppDir() is { } dir) return Path.Combine(dir, "usr/bin/tesseract");
        return File.Exists("/usr/bin/tesseract") ? "/usr/bin/tesseract" : null;
    }

    private static string[] ListLanguages()
    {
        var binary = FindBinary();
        if (binary is null) return [];
        try
        {
            var run = RunProcessAsync(binary, ["--list-langs"], null, ListTimeout).GetAwaiter().GetResult();
            if (run is not { ExitCode: 0 }) return [];
            // First line is "List of available languages (N):".
            return run.Output.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0 && l != "osd").ToArray();
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>The user's language (when installed) plus English (when installed), else the first installed one; null when none.</summary>
    private static string? ChooseLanguage(string[] installed)
    {
        if (installed.Length == 0) return null;
        var chosen = new List<string>();
        var user = CultureInfo.CurrentUICulture.ThreeLetterISOLanguageName;
        if (installed.Contains(user)) chosen.Add(user);
        if (installed.Contains("eng") && !chosen.Contains("eng")) chosen.Add("eng");
        if (chosen.Count == 0) chosen.Add(installed[0]);
        return string.Join('+', chosen);
    }

    // ---- process ----

    private sealed record ProcessRun(int ExitCode, string Output);

    /// <summary>
    /// Runs <paramref name="binary"/> with no shell, <paramref name="stdin"/> written then closed, stdout read up to
    /// <see cref="MaxOutputChars"/> and stderr drained. Null on timeout or when the output is over the cap: the process tree is killed first.
    /// </summary>
    private static async Task<ProcessRun?> RunProcessAsync(string binary, string[] args, byte[]? stdin, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(binary)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (AppDir() is { } dir) info.Environment["TESSDATA_PREFIX"] = Path.Combine(dir, "usr/share/tesseract-ocr/tessdata");
        // One thread per image keeps the engine's own threads from fighting the UI for the cores.
        info.Environment["OMP_THREAD_LIMIT"] = "1";

        using var process = Process.Start(info) ?? throw new InvalidOperationException("tesseract did not start");
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cts.Token);
            var output = ReadCappedAsync(process.StandardOutput, cts.Token);
            try
            {
                if (stdin is not null) await process.StandardInput.BaseStream.WriteAsync(stdin, cts.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process ended before reading everything: its exit code says why.
            }
            var text = await output;
            await errors;
            await process.WaitForExitAsync(cts.Token);
            return text is null ? null : new ProcessRun(process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                }
            }
        }
    }

    /// <summary>All of <paramref name="reader"/>, or null when it holds more than <see cref="MaxOutputChars"/>.</summary>
    private static async Task<string?> ReadCappedAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[16 * 1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (sb.Length + read > MaxOutputChars) return null;
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }

    // ---- PNG ----

    private static byte[]? PixelsOf(SoftwareBitmap bitmap) => ScreenCapture.PixelsOf(bitmap);

    /// <summary>An 8-bit RGB PNG of <paramref name="bitmap"/>; null when its pixels are not held or do not match its size.</summary>
    internal static byte[]? EncodePng(SoftwareBitmap bitmap)
    {
        var (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
        var bgra = PixelsOf(bitmap);
        if (bgra is null || width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4)) return null;

        using var raw = new MemoryStream();
        var row = new byte[width * 3 + 1]; // filter byte 0 (none) first
        using (var zlib = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                var source = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    row[1 + x * 3] = bgra[source + x * 4 + 2];
                    row[2 + x * 3] = bgra[source + x * 4 + 1];
                    row[3 + x * 3] = bgra[source + x * 4];
                }
                zlib.Write(row);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8; // bit depth
        header[9] = 2; // RGB
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, raw.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, byte[] body)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)body.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(body);
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in body) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        stream.Write(number);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();
}
