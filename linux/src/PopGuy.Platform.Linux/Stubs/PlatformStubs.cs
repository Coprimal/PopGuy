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

namespace PopGuy.Platform.Capture
{
    // LINUX-STUB: 11.3
    #region CaptureMode, SelectionCaptureStatus, SelectionCaptureMethod, SelectionCaptureResult, SelectionCapture
    public enum CaptureMode
    {
        Explicit,
        Passive,
    }

    public enum SelectionCaptureStatus
    {
        Captured,
        Empty,
        Unavailable,
        Blocked,
    }

    public enum SelectionCaptureMethod
    {
        None,
        Uia,
        SyntheticCopy,
    }

    public sealed record SelectionCaptureResult(
        SelectionCaptureStatus Status,
        string Text,
        bool IsEditable,
        SelectionCaptureMethod Method,
        string Reason,
        IReadOnlyList<Rectangle> SelectionRects,
        UiaCaptureStatus UiaStatus,
        bool IsTruncated = false,
        ClipboardRestoreResult? ClipboardRestore = null);

    public static class SelectionCapture
    {
        public static Task<SelectionCaptureResult> CaptureAsync(
            CaptureMode mode,
            ForegroundApp app,
            bool fromMouseUp = false,
            Point? mouseReleasePoint = null,
            Func<uint, bool>? isUserKeyDown = null,
            bool keyboardSelectAll = false,
            Func<bool>? selectAllCopyAllowed = null) =>
            Task.FromResult(new SelectionCaptureResult(
                SelectionCaptureStatus.Unavailable, "", false, SelectionCaptureMethod.None, "linuxStub", [],
                UiaCaptureStatus.Unavailable));
    }
    #endregion

    // LINUX-STUB: 11.3
    #region SelectionPipelineEvent, SelectionPipeline
    public sealed record SelectionPipelineEvent(SelectionCaptureResult Capture, ForegroundApp Source, GestureAnchor Anchor, bool FromMouseUp);

    public sealed class SelectionPipeline : IDisposable
    {
        private readonly Channel<SelectionPipelineEvent> _events = Channel.CreateBounded<SelectionPipelineEvent>(1);

        public SelectionPipeline(GlobalInput input, Action<string>? log = null)
        {
        }

        public ChannelReader<SelectionPipelineEvent> Events => _events.Reader;

        public bool Enabled { get; set; }

        public AppSettings? Settings { get; set; }

        public void Handle(MouseEvent mouse)
        {
        }

        public void Handle(KeyEvent key)
        {
        }

        public void Dispose() => _events.Writer.TryComplete();

        public ShortcutModifiers HeldModifiers() => ShortcutModifiers.None;
    }
    #endregion

    // LINUX-STUB: 11.2
    #region UiaCaptureStatus, UiaProbeResult, UiaSelection, UiaPasteTarget, UiaSelectionReader
    public enum UiaCaptureStatus
    {
        Captured,
        Empty,
        Unavailable,
        PasswordField,
    }

    public enum UiaProbeResult
    {
        Present,
        Absent,
        Inconclusive,
    }

    public sealed record UiaSelection(
        UiaCaptureStatus Status,
        string Text,
        bool IsEditable,
        IReadOnlyList<Rectangle> SelectionRects,
        string? FocusedElementHint = null,
        bool IsTruncated = false,
        bool ReadFailed = false);

    public sealed record UiaPasteTarget(bool? IsEditable, string? FocusedElementHint, bool IsPassword = false);

    public static class UiaSelectionReader
    {
        public static UiaSelection ReadFocused() => new(UiaCaptureStatus.Unavailable, "", false, []);

        public static UiaProbeResult Probe(bool searchDocument) => UiaProbeResult.Inconclusive;

        public static UiaPasteTarget ProbePasteTarget() => new(null, null);

        public static (Rectangle? Caret, bool IsPassword) ReadCaret() => (null, false);
    }
    #endregion
}

namespace PopGuy.Platform.Input
{
    // LINUX-STUB: 11.4
    #region ChordFire, ChordMonitor
    public sealed record ChordFire(uint Timestamp, ForegroundApp App, string? ClipboardText, bool IsTruncated);

    public sealed class ChordMonitor
    {
        public ChordMonitor(GlobalInput input, ClipboardHistoryCache cache, Action<string>? log = null)
        {
        }

        public event Action<ChordFire>? Fired
        {
            add { }
            remove { }
        }

        public bool Enabled { get; set; } = true;

        public void Apply(AppSettings settings) =>
            Enabled = settings.TriggerChordEnabled && settings.ChordReplacementShortcut is null;

        public void Handle(KeyEvent key)
        {
        }
    }
    #endregion

    // LINUX-STUB: 11.1
    #region KeyEvent, MouseEventKind, MouseEvent, GlobalInput
    public readonly record struct KeyEvent(
        uint VirtualKey, uint ScanCode, bool IsKeyDown, uint Timestamp, bool Injected, bool IsPopGuyMarker, uint? ClipboardSequence,
        bool Swallowed = false)
    {
        public const uint OtherKey = 0;

        public bool IsKeyUp => !IsKeyDown;

        public bool IsOtherKey => VirtualKey == OtherKey;
    }

    public enum MouseEventKind
    {
        Move,
        LeftDown,
        LeftUp,
        RightDown,
        RightUp,
        MiddleDown,
        MiddleUp,
        XDown,
        XUp,
        Wheel,
        HorizontalWheel,
    }

    public readonly record struct MouseEvent(
        MouseEventKind Kind, int X, int Y, int WheelDelta, int XButton, uint Timestamp, bool Injected, bool IsPopGuyMarker, int ClickCount);

    public sealed class GlobalInput : IDisposable
    {
        public const int ErrorAlreadyRegistered = 1409;

        private readonly Channel<KeyEvent> _keys = Channel.CreateBounded<KeyEvent>(1);
        private readonly Channel<MouseEvent> _mouse = Channel.CreateBounded<MouseEvent>(1);
        private readonly Channel<int> _hotKeys = Channel.CreateBounded<int>(1);
        private nint _swallowEnterFor;

        public GlobalInput(Action<string>? log = null, bool includeMouseMoves = false)
        {
        }

        public ChannelReader<KeyEvent> Keys => _keys.Reader;

        public ChannelReader<MouseEvent> Mouse => _mouse.Reader;

        public ChannelReader<int> HotKeys => _hotKeys.Reader;

        public nint SwallowEnterFor => Volatile.Read(ref _swallowEnterFor);

        public bool ArmEnterFor(nint expected, nint target) =>
            Interlocked.CompareExchange(ref _swallowEnterFor, target, expected) == expected;

        public bool IsUserKeyDown(uint virtualKey) => false;

        public int Register(HotKeyModifiers modifiers, uint virtualKey) => 0;

        public void Unregister(int id)
        {
        }

        public void Dispose()
        {
            _keys.Writer.TryComplete();
            _mouse.Writer.TryComplete();
            _hotKeys.Writer.TryComplete();
        }
    }
    #endregion

    // LINUX-STUB: 13.3
    #region HotKeyModifiers, HotkeyStatus, HotkeyRegistration, HotkeyService
    [Flags]
    public enum HotKeyModifiers : uint
    {
        None = 0,
        Alt = 0x1,
        Control = 0x2,
        Shift = 0x4,
        Win = 0x8,
    }

    public enum HotkeyStatus
    {
        Registered,
        InUse,
        Invalid,
    }

    public sealed record HotkeyRegistration(ActionIdentifier Id, Shortcut Shortcut, HotkeyStatus Status);

    public sealed class HotkeyService : IDisposable
    {
        public static ActionIdentifier ChordReplacementId { get; } =
            ActionIdentifier.Custom(Guid.Parse("00000000-0000-0000-0000-000000504F50"));

        public static ActionIdentifier OcrCaptureId { get; } =
            ActionIdentifier.Custom(Guid.Parse("00000000-0000-0000-0000-00004F4352AA"));

        public static ActionIdentifier ComposeId { get; } =
            ActionIdentifier.Custom(Guid.Parse("00000000-0000-0000-0000-0000434F4D50"));

        public static ActionIdentifier EmojiPickerId { get; } =
            ActionIdentifier.Custom(Guid.Parse("00000000-0000-0000-0000-0000454D4F4A"));

        public HotkeyService(GlobalInput input, Action<string>? log = null)
        {
        }

        public event Action<ActionIdentifier>? Fired
        {
            add { }
            remove { }
        }

        public IReadOnlyList<HotkeyRegistration> Registrations { get; } = [];

        public IReadOnlyList<HotkeyRegistration> Apply(AppSettings settings) => Registrations;

        public void Dispose()
        {
        }
    }
    #endregion

}

namespace PopGuy.Platform.Ocr
{
    // LINUX-STUB: 15.2
    #region OcrFailure, OcrOutcome, OcrRecognizer
    public enum OcrFailure
    {
        NoLanguage,
        Failed,
    }

    public sealed record OcrOutcome(string Text, OcrFailure? Failure = null, string? Message = null)
    {
        public bool Succeeded => Failure is null;
    }

    public static class OcrRecognizer
    {
        public static Task<OcrOutcome> RecognizeAsync(SoftwareBitmap bitmap) =>
            Task.FromResult(new OcrOutcome("", OcrFailure.Failed, "linuxStub"));
    }
    #endregion

    // LINUX-STUB: 15.1
    #region ScreenCapture
    public static class ScreenCapture
    {
        public static Rectangle VirtualScreen() => Rectangle.Empty;

        public static SoftwareBitmap? Capture(Rectangle rectPx) => null;

        public static SoftwareBitmap?[] Crop(SoftwareBitmap source, IReadOnlyList<Rectangle> rectsPx) =>
            new SoftwareBitmap?[rectsPx.Count];
    }
    #endregion
}

namespace PopGuy.Platform.Speech
{
    // LINUX-STUB: 15.4
    #region AudioPlayback
    public sealed class AudioPlayback : IAudioPlayback
    {
        public Task PlayAsync(Stream audio, string contentType, Action started, CancellationToken ct) => Task.CompletedTask;
    }
    #endregion

    // LINUX-STUB: 15.3
    #region SystemTts
    public sealed class SystemTts : ISystemTts
    {
        public IReadOnlyList<SystemVoice> Voices() => [];

        public Task<Stream> SynthesizeAsync(string text, string? voiceId, float rate, float pitch, CancellationToken ct) =>
            Task.FromResult<Stream>(Stream.Null);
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

    // LINUX-STUB: 14.1
    #region CredentialStore
    public sealed class CredentialStore : ISecretStore
    {
        public const int MaxSecretBytes = 2560;

        public string? Get(string id) => null;

        public void Set(string id, string secret)
        {
        }

        public bool Delete(string id) => false;
    }
    #endregion

    // LINUX-STUB: 14.1
    #region LaunchAtLogin
    public static class LaunchAtLogin
    {
        public const string ValueName = "PopGuy";

        public static bool IsEnabled() => false;

        public static void SetEnabled(bool enabled)
        {
        }
    }
    #endregion

    // LINUX-STUB: 14.2
    #region NotifyIconMenuItem, NotifyIcon
    public sealed record NotifyIconMenuItem(string? Text, Action? Click = null, bool Enabled = true, bool Checked = false)
    {
        public static NotifyIconMenuItem Separator { get; } = new((string?)null);
    }

    public sealed class NotifyIcon : IDisposable
    {
        public NotifyIcon(string iconPath, bool dimmed, string tooltip, Action<string>? log = null, bool badged = false)
        {
        }

        public event Action? Clicked
        {
            add { }
            remove { }
        }

        public event Action? SessionEnding
        {
            add { }
            remove { }
        }

        public event Action? TaskbarThemeChanged
        {
            add { }
            remove { }
        }

        public Func<IReadOnlyList<NotifyIconMenuItem>>? MenuItems { get; set; }

        public static bool TaskbarUsesLightTheme() => false;

        public void SetIcon(string iconPath, bool dimmed, bool badged = false)
        {
        }

        public void Dispose()
        {
        }
    }
    #endregion
}
