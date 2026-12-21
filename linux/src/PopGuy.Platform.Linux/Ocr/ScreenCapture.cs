using System.Buffers.Binary;
using System.Drawing;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using PopGuy.Linux.Core.Session;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Session;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Ocr;

/// <summary>
/// A screenshot of a screen region for OCR, the Linux twin of the Windows ScreenCapture: the session backend grabs the
/// pixels (XGetImage on X11, the xdg-desktop-portal Screenshot on GNOME Wayland) and they leave here as an opaque BGRA8
/// <see cref="SoftwareBitmap"/>. Any thread; the calls block while the grab runs. Pixel data is never logged.
/// </summary>
public static class ScreenCapture
{
    /// <summary>The most pixels one capture or crop may hold (about 200 MB of BGRA).</summary>
    internal const int MaxPixels = 50_000_000;

    private const int MaxPngSide = 16384;
    private const long MaxPngBytes = 256L * 1024 * 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The screen in X pixels, origin (0, 0): the X root window's size (under XWayland on Wayland, the best value that
    /// needs no portal; it is in logical pixels there, the portal image is in physical ones). Empty when there is no X server.
    /// </summary>
    public static Rectangle VirtualScreen()
    {
        if (!OperatingSystem.IsLinux()) return Rectangle.Empty;
        return X11.Run(d =>
        {
            var screen = X11.XDefaultScreen(d);
            return new Rectangle(0, 0, X11.XDisplayWidth(d, screen), X11.XDisplayHeight(d, screen));
        }, Rectangle.Empty);
    }

    /// <summary>
    /// The pixels of <paramref name="rectPx"/> (X pixels of the virtual screen) as an opaque BGRA8 bitmap the caller
    /// disposes; only the part on the screen is captured. Null when that part is empty or the session refused (on GNOME
    /// Wayland the first call asks the user for permission). Hide PopGuy's own overlay first.
    /// </summary>
    public static SoftwareBitmap? Capture(Rectangle rectPx)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return LinuxSession.Backend.ScreenshotArea(rectPx).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// On GNOME Wayland, asks for the screenshot permission now, by taking one portal screenshot and deleting it. GNOME
    /// shows the portal's access dialog only while the asking app has the focus, which a hotkey or tray capture never
    /// has: call it while a PopGuy window is focused (turning OCR on in Settings). Once allowed, GNOME remembers it. Does
    /// nothing elsewhere; runs off the calling thread and never throws.
    /// </summary>
    public static void RequestPermission()
    {
        if (!OperatingSystem.IsLinux() || LinuxSession.Kind != SessionKind.GnomeWayland) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await Portal.ScreenshotAsync(CancellationToken.None).ConfigureAwait(false) is { } path) File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        });
    }

    /// <summary>
    /// The pixels of each of <paramref name="rectsPx"/> (relative to the top-left of <paramref name="source"/>, a BGRA8
    /// bitmap such as <see cref="Capture"/>'s) as new bitmaps the caller disposes, in the same order. Only the part of a
    /// rect inside the source is copied; null for a rect whose part is empty, every one null when the source is not BGRA8.
    /// </summary>
    public static SoftwareBitmap?[] Crop(SoftwareBitmap source, IReadOnlyList<Rectangle> rectsPx)
    {
        var crops = new SoftwareBitmap?[rectsPx.Count];
        try
        {
            if (source.BitmapPixelFormat != BitmapPixelFormat.Bgra8) return crops;
            var bounds = new Rectangle(0, 0, source.PixelWidth, source.PixelHeight);
            var sourceStride = source.PixelWidth * 4;
            // Uno does not implement SoftwareBitmap.CopyToBuffer: the pixels come from the copy kept at creation.
            if (!Pixels.TryGetValue(source, out var pixels) || pixels.Length != checked(sourceStride * source.PixelHeight)) return crops;
            var scale = Scales.TryGetValue(source, out var s) ? s : null;
            for (var i = 0; i < crops.Length; i++)
            {
                var rect = Rectangle.Intersect(scale is null ? rectsPx[i] : scale.Apply(rectsPx[i]), bounds);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                var stride = rect.Width * 4;
                var cropped = new byte[checked(stride * rect.Height)];
                for (var row = 0; row < rect.Height; row++)
                    Buffer.BlockCopy(pixels, (rect.Y + row) * sourceStride + rect.X * 4, cropped, row * stride, stride);
                crops[i] = CreateBitmap(cropped, rect.Width, rect.Height, source.BitmapAlphaMode);
            }
        }
        catch (Exception e) when (e is NotImplementedException or NotSupportedException or OverflowException)
        {
            foreach (var crop in crops) crop?.Dispose();
            return new SoftwareBitmap?[rectsPx.Count];
        }
        return crops;
    }

    /// <summary>The BGRA8 pixels of every bitmap made here, for <see cref="Crop"/> (Uno cannot read them back); freed with the bitmap.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SoftwareBitmap, byte[]> Pixels = new();

    /// <summary>
    /// Image pixels per X pixel of a bitmap whose pixels are not X pixels: the portal screenshot is in physical pixels,
    /// the X root is not under a fractional scale (XWayland native scaling). <see cref="Crop"/> maps its rects with it.
    /// </summary>
    internal sealed record PixelScale(double X, double Y)
    {
        /// <summary><paramref name="rectPx"/> (X pixels) in image pixels, grown outward to whole pixels.</summary>
        public Rectangle Apply(Rectangle rectPx) => Rectangle.FromLTRB(
            (int)Math.Floor(rectPx.Left * X), (int)Math.Floor(rectPx.Top * Y),
            (int)Math.Ceiling(rectPx.Right * X), (int)Math.Ceiling(rectPx.Bottom * Y));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SoftwareBitmap, PixelScale> Scales = new();

    /// <summary>Records that <paramref name="bitmap"/> holds <paramref name="scale"/> image pixels per X pixel (see <see cref="Crop"/>).</summary>
    internal static void SetScale(SoftwareBitmap bitmap, PixelScale scale) => Scales.AddOrUpdate(bitmap, scale);

    /// <summary>The BGRA8 pixels kept for a bitmap made here (null for any other bitmap).</summary>
    internal static byte[]? PixelsOf(SoftwareBitmap bitmap) => Pixels.TryGetValue(bitmap, out var pixels) ? pixels : null;

    /// <summary>An opaque BGRA8 bitmap over a copy of <paramref name="bgra"/> (rows without padding).</summary>
    internal static SoftwareBitmap? CreateBitmap(byte[] bgra, int width, int height, BitmapAlphaMode alpha = BitmapAlphaMode.Premultiplied)
    {
        try
        {
            var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, alpha);
            Pixels.AddOrUpdate(bitmap, bgra);
            return bitmap;
        }
        catch (Exception e) when (e is NotImplementedException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    // ---- X11: XGetImage on the root window ----

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct XImage
    {
        public int Width, Height, XOffset, Format;
        public byte* Data;
        public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel;
        public nuint RedMask, GreenMask, BlueMask;
    }

    private static class Native
    {
        [DllImport(X11.LibX11, ExactSpelling = true)]
        public static extern unsafe XImage* XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);

        [DllImport(X11.LibX11, ExactSpelling = true)]
        public static extern unsafe int XDestroyImage(XImage* image);
    }

    /// <summary>
    /// X11 backend: the part of <paramref name="rectPx"/> on the root window as BGRA8, opaque. Null when the part is
    /// empty or over <see cref="MaxPixels"/>, the server refuses (BadMatch) or the pixel layout is not 32 bit BGRX.
    /// </summary>
    internal static unsafe SoftwareBitmap? GrabRoot(Rectangle rectPx)
    {
        byte[]? pixels = null;
        var size = Size.Empty;
        var ok = X11.Run(d =>
        {
            var screen = X11.XDefaultScreen(d);
            var rect = Rectangle.Intersect(rectPx, new Rectangle(0, 0, X11.XDisplayWidth(d, screen), X11.XDisplayHeight(d, screen)));
            if (rect.Width <= 0 || rect.Height <= 0 || (long)rect.Width * rect.Height > MaxPixels) return false;
            const int zPixmap = 2;
            var image = Native.XGetImage(d, X11.Root(d), rect.X, rect.Y, (uint)rect.Width, (uint)rect.Height, nuint.MaxValue, zPixmap);
            if (image is null) return false;
            try
            {
                if (image->BitsPerPixel != 32 || image->ByteOrder != 0 || image->RedMask != 0xFF0000 || image->GreenMask != 0xFF00
                    || image->BlueMask != 0xFF || image->Width != rect.Width || image->Height != rect.Height
                    || image->BytesPerLine < rect.Width * 4 || image->Data is null) return false;
                var bytes = new byte[checked(rect.Width * rect.Height * 4)];
                for (var row = 0; row < rect.Height; row++)
                {
                    var source = new ReadOnlySpan<byte>(image->Data + (long)row * image->BytesPerLine, rect.Width * 4);
                    var target = bytes.AsSpan(row * rect.Width * 4, rect.Width * 4);
                    source.CopyTo(target);
                    // BGRX: the X server leaves the fourth byte undefined; made opaque.
                    for (var i = 3; i < target.Length; i += 4) target[i] = 0xFF;
                }
                pixels = bytes;
                size = rect.Size;
                return true;
            }
            finally
            {
                Native.XDestroyImage(image);
            }
        }, false);
        return ok && pixels is not null ? CreateBitmap(pixels, size.Width, size.Height) : null;
    }

    // ---- Portal screenshot: a PNG file, decoded and cropped ----

    /// <summary>
    /// Decodes the non-interlaced 8-bit RGB or RGBA PNG <paramref name="png"/> keeping only <paramref name="region"/>
    /// (given the image's width and height; clamped to the image): BGRA8 opaque pixels of <paramref name="rect"/>. Rows are
    /// inflated one at a time, so only the region is held. False for anything else, a damaged file or a region over
    /// <see cref="MaxPixels"/>.
    /// </summary>
    internal static bool TryDecodePngRegion(byte[] png, Func<int, int, Rectangle> region, out Rectangle rect, out byte[] bgra)
    {
        rect = default;
        bgra = [];
        if (png.Length < 33 || png.Length > MaxPngBytes || !png.AsSpan(0, 8).SequenceEqual(PngSignature)) return false;
        int width = 0, height = 0, channels = 0;
        using var data = new MemoryStream();
        var position = 8;
        while (position + 12 <= png.Length)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(position, 4));
            if (length > png.Length - position - 12) return false;
            var type = png.AsSpan(position + 4, 4);
            var body = png.AsSpan(position + 8, (int)length);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (body.Length != 13 || body[8] != 8 || body[10] != 0 || body[11] != 0 || body[12] != 0) return false;
                var w = BinaryPrimitives.ReadUInt32BigEndian(body);
                var h = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                channels = body[9] switch { 2 => 3, 6 => 4, _ => 0 };
                if (channels == 0 || w == 0 || h == 0 || w > MaxPngSide || h > MaxPngSide) return false;
                (width, height) = ((int)w, (int)h);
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

        rect = Rectangle.Intersect(region(width, height), new Rectangle(0, 0, width, height));
        if (rect.Width <= 0 || rect.Height <= 0 || (long)rect.Width * rect.Height > MaxPixels) return false;
        var output = new byte[rect.Width * rect.Height * 4];
        var stride = width * channels;
        var line = new byte[stride + 1];
        byte[] current = new byte[stride], previous = new byte[stride];
        try
        {
            data.Position = 0;
            using var zlib = new ZLibStream(data, CompressionMode.Decompress);
            for (var y = 0; y < rect.Bottom; y++)
            {
                zlib.ReadExactly(line);
                if (!Unfilter(line, current, previous, channels)) return false;
                if (y >= rect.Y)
                {
                    var target = output.AsSpan((y - rect.Y) * rect.Width * 4, rect.Width * 4);
                    for (var x = 0; x < rect.Width; x++)
                    {
                        var s = (rect.X + x) * channels;
                        target[x * 4] = current[s + 2];
                        target[x * 4 + 1] = current[s + 1];
                        target[x * 4 + 2] = current[s];
                        target[x * 4 + 3] = 0xFF;
                    }
                }
                (current, previous) = (previous, current);
            }
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            return false;
        }
        bgra = output;
        return true;
    }

    /// <summary>Undoes the PNG filter of <paramref name="line"/> (filter byte first) into <paramref name="current"/>; false for an unknown filter.</summary>
    private static bool Unfilter(byte[] line, byte[] current, byte[] previous, int bpp)
    {
        var filter = line[0];
        for (var i = 0; i < current.Length; i++)
        {
            int raw = line[i + 1];
            int left = i >= bpp ? current[i - bpp] : 0;
            int up = previous[i];
            int upLeft = i >= bpp ? previous[i - bpp] : 0;
            int predictor;
            switch (filter)
            {
                case 0: predictor = 0; break;
                case 1: predictor = left; break;
                case 2: predictor = up; break;
                case 3: predictor = (left + up) >> 1; break;
                case 4:
                    var p = left + up - upLeft;
                    int pa = Math.Abs(p - left), pb = Math.Abs(p - up), pc = Math.Abs(p - upLeft);
                    predictor = pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft;
                    break;
                default: return false;
            }
            current[i] = (byte)(raw + predictor);
        }
        return true;
    }
}
