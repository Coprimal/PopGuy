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
    // LINUX-STUB: 10.3
    #region CaptureFallbackDecision, CaptureFallbackPolicy
    public readonly record struct CaptureFallbackDecision(bool Allowed, string Reason);

    public static class CaptureFallbackPolicy
    {
        public static CaptureFallbackDecision Decide(
            UiaCaptureStatus status, string? windowClass, string? processName, string? focusedElementHint, bool readFailed,
            bool keyboardSelectAll = false, Func<bool>? selectAllCopyAllowed = null) => new(false, "linuxStub");

        public static string? UnsafeTargetReason(string? windowClass, string? processName, string? focusedElementHint) => null;

        public static bool HostsXtermTerminals(string? processName) => false;

        public static CaptureFallbackDecision Decide(UiaSelection selection, nint window) => new(false, "linuxStub");

        public static string? ClassNameOf(nint window) => null;

        public static string? ProcessNameOf(nint window) => null;
    }
    #endregion

    // LINUX-STUB: 10.2
    #region ClipboardSnapshot, ClipboardRestoreResult, ClipboardGuard, ClipboardTransaction, ClipboardHistoryCache
    public sealed class ClipboardSnapshot : IDisposable
    {
        public uint SequenceNumber => 0;

        public long TotalBytes => 0;

        public bool IsTooLarge => false;

        public int SkippedFormatCount => 0;

        public bool IsExcludedFromMonitoring => false;

        public bool IsDataOmitted => false;

        public bool IsComplete => !IsTooLarge && SkippedFormatCount == 0 && !IsDataOmitted;

        public int FormatCount => 0;

        public void Dispose()
        {
        }
    }

    public enum ClipboardRestoreResult
    {
        Restored,
        Unchanged,
        SkippedClipboardChanged,
        NotRestorable,
        Failed,
    }

    public static class ClipboardGuard
    {
        public static uint SequenceNumber => 0;

        public static ClipboardSnapshot? Snapshot() => null;

        public static bool Restore(ClipboardSnapshot snapshot) => false;

        public static ClipboardRestoreResult RestoreIfUnchanged(ClipboardSnapshot snapshot, uint expectedSequence) =>
            ClipboardRestoreResult.NotRestorable;

        public static bool WriteText(string text, bool excludeFromHistory, ClipboardSnapshot? restoreOnFailure = null) => false;

        public static string? ReadText() => null;

        public static bool WaitForChange(uint sequenceBefore, TimeSpan? timeout = null) => false;
    }

    public sealed class ClipboardTransaction : IDisposable
    {
        public uint SequenceBefore => 0;

        public long SavedBytes => 0;

        public static bool TryBegin([NotNullWhen(true)] out ClipboardTransaction? transaction, [NotNullWhen(false)] out string? refusal)
        {
            transaction = null;
            refusal = "linuxStub";
            return false;
        }

        public bool WriteText(string text, bool excludeFromHistory) => false;

        public void MarkCurrentAsOwn()
        {
        }

        public ClipboardRestoreResult Restore() => ClipboardRestoreResult.NotRestorable;

        public void Dispose()
        {
        }
    }

    public sealed class ClipboardHistoryCache : IDisposable
    {
        public ClipboardHistoryCache(Action<string>? log = null)
        {
        }

        public void MarkArming(uint sequenceNumber)
        {
        }

        public void CompleteArming(uint sequenceNumber)
        {
        }

        public bool TryGetBefore(uint sequenceNumber, [NotNullWhen(true)] out ClipboardSnapshot? snapshot)
        {
            snapshot = null;
            return false;
        }

        public void Dispose()
        {
        }
    }
    #endregion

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

    // LINUX-STUB: 10.3
    #region InputSendResult, InputSynth
    public enum InputSendResult
    {
        Sent,
        NotInserted,
        Aborted,
    }

    public static class InputSynth
    {
        public const uint Marker = 0x50475559;

        public static InputSendResult SendCopy(Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
            InputSendResult.NotInserted;

        public static InputSendResult SendPaste(Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
            InputSendResult.NotInserted;

        public static InputSendResult SendEnter(Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
            InputSendResult.NotInserted;

        public static InputSendResult SendUnicode(string text, Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
            InputSendResult.NotInserted;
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

namespace PopGuy.Platform.Output
{
    // LINUX-STUB: 10.4
    #region PasteBackStatus, PasteBackResult, PasteBack
    public enum PasteBackStatus
    {
        Pasted,
        Blocked,
        Refused,
    }

    public sealed record PasteBackResult(PasteBackStatus Status, string Reason, ClipboardRestoreResult? ClipboardRestore = null);

    public static class PasteBack
    {
        public static Task<PasteBackResult> PasteAsync(string text, ForegroundApp source, Func<uint, bool>? isUserKeyDown = null) =>
            Task.FromResult(new PasteBackResult(PasteBackStatus.Refused, "linuxStub"));

        public static Task<PasteBackResult> PasteForComposeAsync(
            string text, nint target, Func<uint, bool>? isUserKeyDown = null, Action<string>? log = null) =>
            Task.FromResult(new PasteBackResult(PasteBackStatus.Refused, "linuxStub"));

        public static Task<PasteBackResult> TypeForEmojiAsync(
            string text, ForegroundApp source, Func<uint, bool>? isUserKeyDown = null, Action<string>? log = null) =>
            Task.FromResult(new PasteBackResult(PasteBackStatus.Refused, "linuxStub"));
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

    // LINUX-STUB: 9.2
    #region ForegroundApp
    public sealed record ForegroundApp(nint Hwnd, uint ProcessId, string? Exe, string DisplayName, bool IsElevated, bool IsOwnProcess)
    {
        public static ForegroundApp Snapshot() => new(0, 0, null, "", IsElevated: false, IsOwnProcess: false);

        public static ForegroundApp Of(nint hwnd) => new(hwnd, 0, null, "", IsElevated: false, IsOwnProcess: false);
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

namespace PopGuy.Platform.Windowing
{
    // LINUX-STUB: 9.2
    #region ForegroundGuard
    public static class ForegroundGuard
    {
        public static bool IsStill(nint source) => source != 0;
    }
    #endregion

    // LINUX-STUB: 9.3
    #region MonitorInfo
    public static class MonitorInfo
    {
        public static Rectangle WorkArea(Point point) => new(0, 0, 1920, 1080);

        public static uint Dpi(Point point) => 96;

        public static double Scale(Point point) => Dpi(point) / 96.0;
    }
    #endregion

    // LINUX-STUB: 9.3
    #region ToolbarWindowMessage, ToolbarWindowStyle
    public readonly record struct ToolbarWindowMessage(nint Hwnd, string ClassName, string Message, string Detail);

    public static class ToolbarWindowStyle
    {
        public static bool Apply(nint hwnd) => false;

        public static bool SetBounds(nint hwnd, Rectangle bounds) => false;

        public static bool Move(nint hwnd, int x, int y) => false;

        public static bool Resize(nint hwnd, int width, int height) => false;

        public static Rectangle WindowRect(nint hwnd) => Rectangle.Empty;

        public static Size FrameExtent(nint hwnd) => Size.Empty;

        public static bool IsAlive(nint hwnd) => hwnd != 0;

        public static nint ForegroundWindow() => 0;

        public static uint ProcessIdOf(nint hwnd) => 0;

        public static bool IsToolbarOrOwned(nint window, nint toolbar) => window != 0 && window == toolbar;

        public static bool IsToolbarOrOwnedAt(Point point, nint toolbar) => false;

        public static bool IsToolbarOrOwnedForeground(nint toolbar) => false;

        public static nint RememberForeground(nint toolbar) => 0;

        public static bool HandBackForeground(nint toolbar, nint source) => false;

        public static bool SetForeground(nint window) => false;

        public static bool ForceForeground(nint hwnd) => false;

        public static bool AllowForegroundFor(uint processId) => false;

        public static bool AllowActivation(nint hwnd, bool allow) => false;

        public static bool IsActivationAllowed(nint toolbar) => false;

        public static void SetActivationRegion(nint toolbar, Rectangle clientRegion)
        {
        }

        public static bool IsPrimaryButtonDown() => false;

        public static int SubclassNoActivate(nint toolbar, Action<ToolbarWindowMessage>? onMessage) => 0;

        public static Point CursorPosition() => Point.Empty;

        public static uint DpiAt(Point point) => MonitorInfo.Dpi(point);

        public static Rectangle MonitorWorkArea(Point point) => MonitorInfo.WorkArea(point);
    }
    #endregion
}
