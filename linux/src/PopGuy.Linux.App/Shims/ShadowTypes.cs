// Linux shims: shadow types with the same full name as Uno's not-implemented (or Windows-shaped) ones. A type of the head
// wins over the same full name from a referenced assembly (CS0436, suppressed in the csproj by design), so the shared App
// compiles unchanged and calls these. Nothing here edits a shared file.
using System.Diagnostics;
using System.Reflection;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;

namespace Microsoft.UI
{
    /// <summary>
    /// Win32Interop: the Linux head has no HWND. A window's handle is its X11 window id (XID): <see cref="XidOf"/> maps the
    /// WinUI window id to it once the X11 backend is up; until then the id's value stands in for the handle.
    /// </summary>
    internal static class Win32Interop
    {
        /// <summary>The X11 backend plugs the XID lookup in here (AppWindowShim.Handle, set by X11Wiring.Install).</summary>
        public static Func<WindowId, nint>? XidOf { get; set; }

        public static nint GetWindowFromWindowId(WindowId windowId) =>
            XidOf?.Invoke(windowId) ?? unchecked((nint)windowId.Value);

        public static WindowId GetWindowIdFromWindow(nint hwnd) => new() { Value = unchecked((ulong)((long)hwnd & ~PopGuy.Shims.X11Wiring.PseudoBit)) };
    }
}

namespace Microsoft.UI.Windowing
{
    /// <summary>
    /// DisplayArea: Uno's is not implemented on desktop. The monitor list comes from <see cref="Provider"/>, which the
    /// platform layer replaces with the real X11 monitors; until then one 1920 x 1080 monitor.
    /// Shadow of the Windows type the shared App calls.
    /// </summary>
    internal sealed class DisplayArea
    {
        public static Func<IReadOnlyList<RectInt32>> Provider { get; set; } = () => [new RectInt32(0, 0, 1920, 1080)];

        private DisplayArea(RectInt32 bounds)
        {
            OuterBounds = bounds;
            WorkArea = bounds;
        }

        public RectInt32 OuterBounds { get; }

        public RectInt32 WorkArea { get; }

        public static IReadOnlyList<DisplayArea> FindAll() => [.. Provider().Select(b => new DisplayArea(b))];

        public static DisplayArea? GetFromPoint(PointInt32 point, DisplayAreaFallback fallback)
        {
            var all = FindAll();
            foreach (var d in all)
            {
                if (point.X >= d.OuterBounds.X && point.X < d.OuterBounds.X + d.OuterBounds.Width
                    && point.Y >= d.OuterBounds.Y && point.Y < d.OuterBounds.Y + d.OuterBounds.Height) return d;
            }
            return fallback == DisplayAreaFallback.None || all.Count == 0 ? null : all[0];
        }

        public static DisplayArea? GetFromRect(RectInt32 rect, DisplayAreaFallback fallback) =>
            GetFromPoint(new PointInt32(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2)), fallback);

        public static DisplayArea GetFromWindowId(WindowId windowId, DisplayAreaFallback fallback) => FindAll()[0];
    }
}

namespace Windows.System
{
    /// <summary>
    /// Launcher: opens the links Core's LaunchPolicy accepts (http, https, mailto) with xdg-open, nothing else. No shell:
    /// the URI is one argument. The URI is never logged.
    /// </summary>
    internal static class Launcher
    {
        public static IAsyncOperation<bool> LaunchUriAsync(Uri uri) => Task.Run(() => Launch(uri)).AsAsyncOperation();

        private static bool Launch(Uri uri)
        {
            // The policy sees the original text (control characters, scheme); xdg-open gets its normalized form.
            var accepted = PopGuy.Linux.Core.SystemServices.LaunchPolicy.Accept(uri.IsAbsoluteUri ? uri.OriginalString : null);
            if (accepted is null || !OperatingSystem.IsLinux()) return false;
            try
            {
                var start = new ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add(accepted); // no "--": xdg-open rejects unknown options
                using var process = Process.Start(start);
                return process is not null;
            }
            catch (Exception e) when (e is global::System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }
    }
}

namespace Windows.ApplicationModel.DataTransfer
{
    /// <summary>
    /// Clipboard: forwards to Uno's own static class (found through the assembly that holds <see cref="DataPackage"/>), so
    /// the shared App calls one seam the platform layer owns (Uno's behaviour is unchanged).
    /// </summary>
    internal static class Clipboard
    {
        private static readonly Type? Uno = typeof(DataPackage).Assembly.GetType("Windows.ApplicationModel.DataTransfer.Clipboard");

        public static DataPackageView GetContent() => (DataPackageView)Call(nameof(GetContent))!;

        public static void SetContent(DataPackage content) => Call(nameof(SetContent), content);

        public static void Clear() => Call(nameof(Clear));

        public static void Flush() => Call(nameof(Flush));

        private static object? Call(string name, params object[] args)
        {
            var method = Uno?.GetMethod(name, BindingFlags.Public | BindingFlags.Static, args.Select(a => a.GetType()).ToArray())
                ?? throw new PlatformNotSupportedException("The clipboard is not available.");
            try
            {
                return method.Invoke(null, args);
            }
            catch (TargetInvocationException e) when (e.InnerException is { } inner)
            {
                global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }
    }
}

namespace Microsoft.UI.Xaml.Media.Imaging
{
    /// <summary>
    /// SoftwareBitmapSource: Uno's constructor and SetBitmapAsync throw NotImplementedException, which broke the OCR overlay
    /// and the toolbar's OCR thumbnail. This one shows the bitmap's kept BGRA pixels (bitmaps made by ScreenCapture) as a
    /// PNG in a BitmapImage, and converts to it wherever an ImageSource is expected. Not a DependencyObject, so Uno's
    /// bindable metadata does not list a second type of this name.
    /// </summary>
    public sealed class SoftwareBitmapSource : IDisposable
    {
        private readonly BitmapImage _image = new();

        public async Task SetBitmapAsync(global::Windows.Graphics.Imaging.SoftwareBitmap softwareBitmap)
        {
            var png = await Task.Run(() => global::PopGuy.Platform.Ocr.OcrRecognizer.EncodePng(softwareBitmap))
                ?? throw new NotSupportedException("The bitmap's pixels are not available.");
            using var stream = new MemoryStream(png);
            await _image.SetSourceAsync(stream.AsRandomAccessStream());
        }

        public static implicit operator ImageSource?(SoftwareBitmapSource? source) => source?._image;

        public void Dispose()
        {
        }
    }
}
