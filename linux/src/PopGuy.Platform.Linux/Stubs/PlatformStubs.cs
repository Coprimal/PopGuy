// The public API of windows/src/PopGuy.Platform, declared with safe no-op bodies (defaults, never a throw: a throwing
// stub crashes the start). One region per type, marked LINUX-STUB with the task that owns the real Linux file and
// deletes the stub. Signatures mirror the Windows ones; HWND handles stay `nint` (the window id on Linux).
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Threading.Channels;
using PopGuy.Core.Actions;
using PopGuy.Core.Secrets;
using PopGuy.Core.Settings;
using PopGuy.Core.Speak;
using PopGuy.Core.Toolbar;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using PopGuy.Platform.Output;
using PopGuy.Platform.SystemServices;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Browser
{
    // LINUX-STUB: 16.5
    #region BrowserUrlReader
    public static class BrowserUrlReader
    {
        public static bool IsSupportedBrowser(string? exe) => false;

        public static string? ReadHost(nint hwnd, string? exe) => null;
    }
    #endregion
}

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices
{
    // LINUX-STUB: 16.5
    #region AppInfo, AppIconPixels, AppIcons
    public sealed record AppInfo(string Exe, string? Path, string DisplayName);

    public sealed record AppIconPixels(int Width, int Height, uint[] Pixels);

    public static class AppIcons
    {
        public static IReadOnlyList<AppInfo> RunningApps() => [];

        public static AppInfo Resolve(string exe, string? knownPath = null) => new(exe, knownPath, exe);

        public static AppInfo Describe(string path) => new(System.IO.Path.GetFileName(path), path, System.IO.Path.GetFileNameWithoutExtension(path));

        public static AppIconPixels? Load(string path) => null;
    }
    #endregion

    // LINUX-STUB: 16.5
    #region ChildProcessJob
    public sealed class ChildProcessJob : IDisposable
    {
        public static ChildProcessJob Shared { get; } = new();

        public static ChildProcessJob Scripts { get; } = new();

        public void Assign(Process process)
        {
        }

        public void Dispose()
        {
        }
    }
    #endregion
}
