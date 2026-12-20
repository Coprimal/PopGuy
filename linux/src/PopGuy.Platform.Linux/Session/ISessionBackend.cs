using System.Drawing;
using System.Threading.Channels;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Session;

/// <summary>The result of reading the primary selection: the text (null when none or unreadable) and whether it exceeded the size cap.</summary>
public sealed record PrimaryReadResult(string? Text, bool TooLarge)
{
    /// <summary>Nothing readable.</summary>
    public static PrimaryReadResult None { get; } = new(null, false);
}

/// <summary>
/// Everything that differs between the X11 and the GNOME Wayland sessions. Platform types never branch on the
/// session: they call <see cref="LinuxSession.Backend"/>. Window ids are <see cref="nint"/> (0 = none), as the
/// Platform stubs model HWNDs; rectangles are pixels.
/// </summary>
public interface ISessionBackend
{
    /// <summary>The pointer position in screen pixels.</summary>
    Point PointerPosition();

    /// <summary>Global mouse events.</summary>
    ChannelReader<MouseEvent> Mouse { get; }

    /// <summary>Global key events.</summary>
    ChannelReader<KeyEvent> Keys { get; }

    /// <summary>
    /// Starts delivering <see cref="Mouse"/> and <see cref="Keys"/> (mouse moves only when <paramref name="includeMouseMoves"/>).
    /// Failures are reported through <paramref name="log"/>, never thrown: the channels then stay silent. A backend
    /// without global input (GNOME Wayland until 13.2) does nothing.
    /// </summary>
    void StartInput(bool includeMouseMoves, Action<string>? log) { }

    /// <summary>Stops the input thread, releases any grab and completes <see cref="Mouse"/> and <see cref="Keys"/>. Final: input cannot be started again.</summary>
    void StopInput() { }

    /// <summary>Whether the user (not PopGuy's own synthetic keys) holds the modifier <paramref name="virtualKey"/> (sided or generic Windows virtual key).</summary>
    bool IsUserKeyDown(uint virtualKey) => false;

    /// <summary>The window whose next Enter is being swallowed (see <see cref="ArmEnter"/>); 0 when none.</summary>
    nint SwallowEnterFor => 0;

    /// <summary>Raised when the Ctrl+C+C chord fires.</summary>
    event Action<ChordFire>? ChordFired;

    /// <summary>The focused window id, or 0.</summary>
    nint FocusedWindow();

    /// <summary>The title of window <paramref name="window"/>, or null when unknown.</summary>
    string? WindowTitle(nint window);

    /// <summary>The topmost ordinary application window id, or 0.</summary>
    nint TopAppWindow();

    /// <summary>Activates (focuses) <paramref name="window"/>; false when it could not.</summary>
    bool ActivateWindow(nint window);

    /// <summary>Reads the primary selection, up to <paramref name="maxBytes"/>.</summary>
    PrimaryReadResult ReadPrimary(int maxBytes);

    /// <summary>A counter that changes whenever the primary selection changes.</summary>
    uint PrimarySequence();

    /// <summary>A counter that changes whenever the clipboard changes.</summary>
    uint ClipboardSequence();

    /// <summary>
    /// PopGuy is about to take over or release the CLIPBOARD itself (<see cref="ClipboardGuard"/>'s write and restore).
    /// The Shell backend, which detects the Ctrl+C+C chord from owner-change signals, then ignores the one signal this
    /// causes (only for a short while: a write that causes none must not swallow a later user copy). X11 has nothing to do.
    /// </summary>
    void NotifyOwnClipboardWrite() { }

    /// <summary>
    /// Sends <paramref name="chord"/> to the focused app; false when it was not sent. The X11 backend supports every
    /// <see cref="KeyChord"/> value. The Shell (GNOME Wayland) backend returns false for <see cref="KeyChord.Enter"/>
    /// and <see cref="KeyChord.ShiftInsert"/>.
    /// </summary>
    bool SendKeys(KeyChord chord);

    /// <summary>
    /// Arms swallowing of the next Enter for window <paramref name="target"/> if the armed window is still
    /// <paramref name="expected"/> (compare-exchange); false when another window was armed meanwhile.
    /// </summary>
    bool ArmEnter(nint expected, nint target);

    /// <summary>Captures the screen area <paramref name="rectPx"/>; null when it failed.</summary>
    Task<SoftwareBitmap?> ScreenshotArea(Rectangle rectPx);

    /// <summary>
    /// Registers a global hotkey (the id comes back through <see cref="HotkeyPressed"/>): the id (more than 0); 0 when it
    /// cannot be registered (a key with no layout-independent keysym, too many hotkeys, no way to grab it); -1 when another
    /// client or another hotkey here already holds it. On GNOME Wayland the portal may still refuse later (the dialog is
    /// cancelled): that is logged and the id never fires.
    /// </summary>
    int RegisterHotkey(HotKeyModifiers modifiers, uint keyCode);

    /// <summary>Releases the hotkey <paramref name="id"/>.</summary>
    void UnregisterHotkey(int id) { }

    /// <summary>
    /// A registered hotkey was pressed (a key repeat is no press): its id and nothing else. May be raised on the backend's
    /// input thread, so a subscriber must return at once.
    /// </summary>
    event Action<int>? HotkeyPressed;
}
