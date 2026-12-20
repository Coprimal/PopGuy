using System.IO.Compression;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>
/// The tray icon's pixel work, with no D-Bus in it: the frames of the .ico the Windows tray uses (PNG frames, decoded
/// here), the dimmed and badged variants (the same arithmetic as the Windows NotifyIcon) and the StatusNotifierItem
/// pixmap byte order. Pixels are 0xAARRGGBB with straight alpha.
/// </summary>
internal static class NotifyIconPixels
{
    /// <summary>The alpha a dimmed icon keeps, about Fluent's disabled text opacity (as on Windows).</summary>
    public const double DimmedOpacity = 0.4;

    /// <summary>The largest frame taken from the .ico; the 256 px frame would only add a quarter megabyte per update.</summary>
    private const int MaxFrameSize = 64;

    private const int MaxPngPixels = 512;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>One square frame.</summary>
    public readonly record struct Frame(int Size, uint[] Pixels);

    /// <summary>
    /// The PNG frames of the .ico file up to <see cref="MaxFrameSize"/> px, smallest first. A frame that is not a plain
    /// 8-bit RGB or RGBA PNG is skipped; an unreadable file gives no frames (never throws for a bad file).
    /// </summary>
    public static IReadOnlyList<Frame> ReadIcoFrames(string path)
    {
        try
        {
            return ParseIco(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<Frame> ParseIco(ReadOnlySpan<byte> ico)
    {
        List<Frame> frames = [];
        if (ico.Length < 6 || ico[0] != 0 || ico[1] != 0 || ico[2] != 1 || ico[3] != 0) return frames;
        int count = ico[4] | ico[5] << 8;
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            if (entry + 16 > ico.Length) break;
            var size = BitConverter.ToUInt32(ico.Slice(entry + 8, 4));
            var offset = BitConverter.ToUInt32(ico.Slice(entry + 12, 4));
            if (offset > ico.Length || size > ico.Length - offset) continue;
            if (TryDecodePng(ico.Slice((int)offset, (int)size), out var width, out var height, out var pixels)
                && width == height && width <= MaxFrameSize)
                frames.Add(new Frame(width, pixels));
        }
        frames.Sort(static (a, b) => a.Size.CompareTo(b.Size));
        return frames;
    }

    /// <summary>Decodes a non-interlaced 8-bit RGB (colour type 2) or RGBA (6) PNG; false for anything else or a damaged file.</summary>
    internal static bool TryDecodePng(ReadOnlySpan<byte> png, out int width, out int height, out uint[] pixels)
    {
        width = height = 0;
        pixels = [];
        if (png.Length < 33 || !png[..8].SequenceEqual(PngSignature)) return false;
        var channels = 0;
        using var data = new MemoryStream();
        var position = 8;
        while (position + 12 <= png.Length)
        {
            var length = (long)ReadBigEndian(png, position);
            var type = png.Slice(position + 4, 4);
            if (length > png.Length - position - 12) return false;
            var body = png.Slice(position + 8, (int)length);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (body.Length != 13 || body[8] != 8 || body[10] != 0 || body[11] != 0 || body[12] != 0) return false;
                width = (int)ReadBigEndian(body, 0);
                height = (int)ReadBigEndian(body, 4);
                channels = body[9] switch { 2 => 3, 6 => 4, _ => 0 };
                if (channels == 0 || width <= 0 || height <= 0 || width > MaxPngPixels || height > MaxPngPixels) return false;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (channels == 0) return false;
                data.Write(body);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
            position += 12 + (int)length;
        }
        if (channels == 0 || data.Length == 0) return false;

        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        try
        {
            data.Position = 0;
            using var zlib = new ZLibStream(data, CompressionMode.Decompress);
            zlib.ReadExactly(raw);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            return false;
        }
        return Unfilter(raw, width, height, channels, out pixels);
    }

    /// <summary><paramref name="logo"/> with every pixel's alpha times <paramref name="opacity"/> (colour channels unchanged).</summary>
    internal static uint[] DimmedPixels(ReadOnlySpan<uint> logo, double opacity)
    {
        var pixels = new uint[logo.Length];
        for (var i = 0; i < logo.Length; i++)
        {
            var alpha = (uint)Math.Round((logo[i] >> 24) * opacity);
            pixels[i] = alpha << 24 | logo[i] & 0xFFFFFF;
        }
        return pixels;
    }

    /// <summary>
    /// Draws the update badge into <paramref name="pixels"/> (<paramref name="size"/> x <paramref name="size"/>): a white
    /// disc, half the icon wide, at the bottom-right corner, holding a bold deep-green down arrow (macOS's badge, as on
    /// Windows). Edges are anti-aliased by 4 x 4 sampling.
    /// </summary>
    internal static void BadgedPixels(uint[] pixels, int size)
    {
        const int samples = 4;
        const int green = 0x1D6D31;
        var diameter = Math.Max(8, size / 2);
        var left = size - diameter;
        var top = size - diameter;
        for (var y = top; y < size; y++)
        {
            for (var x = left; x < size; x++)
            {
                int disc = 0, arrow = 0;
                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        // The sample's position in the disc's unit square, v downwards.
                        var u = (x - left + (sx + 0.5) / samples) / diameter;
                        var v = (y - top + (sy + 0.5) / samples) / diameter;
                        if ((u - 0.5) * (u - 0.5) + (v - 0.5) * (v - 0.5) > 0.25) continue;
                        disc++;
                        var stem = u is >= 0.4 and <= 0.6 && v is >= 0.2 and <= 0.55;
                        var head = v is >= 0.5 and <= 0.8 && Math.Abs(u - 0.5) <= (0.8 - v) / 0.3 * 0.28;
                        if (stem || head) arrow++;
                    }
                }
                if (disc == 0) continue;
                var coverage = disc / (double)(samples * samples);
                var mix = arrow / (double)disc;
                // The disc's colour: white, to green by the arrow's share of the pixel.
                uint Channel(int shift) => (uint)Math.Round(255 * (1 - mix) + ((green >> shift) & 0xFF) * mix);
                var color = Channel(16) << 16 | Channel(8) << 8 | Channel(0);
                // The disc over the icon pixel, straight alpha.
                var below = pixels[y * size + x];
                var belowAlpha = (below >> 24) / 255.0;
                var alpha = coverage + belowAlpha * (1 - coverage);
                uint Over(int shift)
                {
                    var above = ((color >> shift) & 0xFF) * coverage;
                    var beneath = ((below >> shift) & 0xFF) * belowAlpha * (1 - coverage);
                    return (uint)Math.Round((above + beneath) / alpha);
                }
                pixels[y * size + x] = (uint)Math.Round(alpha * 255) << 24 | Over(16) << 16 | Over(8) << 8 | Over(0);
            }
        }
    }

    /// <summary>The frame as shown: dimmed first, then badged (the badge itself is never dimmed), as on Windows.</summary>
    public static Frame Render(Frame frame, bool dimmed, bool badged)
    {
        if (!dimmed && !badged) return frame;
        var pixels = dimmed ? DimmedPixels(frame.Pixels, DimmedOpacity) : (uint[])frame.Pixels.Clone();
        if (badged) BadgedPixels(pixels, frame.Size);
        return new Frame(frame.Size, pixels);
    }

    /// <summary>The StatusNotifierItem pixmap bytes: A, R, G, B per pixel (ARGB32 in network byte order).</summary>
    public static byte[] ToPixmapBytes(ReadOnlySpan<uint> pixels)
    {
        var bytes = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            bytes[i * 4] = (byte)(pixels[i] >> 24);
            bytes[i * 4 + 1] = (byte)(pixels[i] >> 16);
            bytes[i * 4 + 2] = (byte)(pixels[i] >> 8);
            bytes[i * 4 + 3] = (byte)pixels[i];
        }
        return bytes;
    }

    private static uint ReadBigEndian(ReadOnlySpan<byte> bytes, int at) =>
        (uint)bytes[at] << 24 | (uint)bytes[at + 1] << 16 | (uint)bytes[at + 2] << 8 | bytes[at + 3];

    /// <summary>Reverses PNG's row filters (none, sub, up, average, Paeth) in place and packs 0xAARRGGBB.</summary>
    private static bool Unfilter(byte[] raw, int width, int height, int channels, out uint[] pixels)
    {
        var stride = width * channels;
        pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            var row = y * (stride + 1);
            var filter = raw[row];
            if (filter > 4) return false;
            for (var x = 0; x < stride; x++)
            {
                var at = row + 1 + x;
                int left = x >= channels ? raw[at - channels] : 0;
                int up = y > 0 ? raw[at - (stride + 1)] : 0;
                int upLeft = y > 0 && x >= channels ? raw[at - (stride + 1) - channels] : 0;
                var add = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, upLeft),
                    _ => 0,
                };
                raw[at] = (byte)(raw[at] + add);
            }
            for (var x = 0; x < width; x++)
            {
                var at = row + 1 + x * channels;
                uint alpha = channels == 4 ? raw[at + 3] : 255u;
                pixels[y * width + x] = alpha << 24 | (uint)raw[at] << 16 | (uint)raw[at + 1] << 8 | raw[at + 2];
            }
        }
        return true;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
