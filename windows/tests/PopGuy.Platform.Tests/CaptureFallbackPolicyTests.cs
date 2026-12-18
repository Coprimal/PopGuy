using PopGuy.Platform.Capture;
using PopGuy.Platform.Output;

namespace PopGuy.Platform.Tests;

// Security: the synthetic copy (Ctrl+Insert) must never reach a password field, a console or terminal, a remote
// session, an unknown process or an editor's integrated terminal, and must not run when the UI Automation read failed
// (a keyboard select-all in a browser included). One row per refusal class, plus the paths where the fallback is
// allowed. Pure: no clipboard, no window.
public sealed class CaptureFallbackPolicyTests
{
    private const string ChromiumClass = "Chrome_WidgetWin_1";

    [Theory]
    [InlineData(UiaCaptureStatus.PasswordField, ChromiumClass, "chrome", null, false, false, "passwordField")]
    [InlineData(UiaCaptureStatus.Unavailable, "CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", null, false, false, "console")]
    [InlineData(UiaCaptureStatus.Unavailable, "Transparent Windows Client", "wfica32", null, false, false, "remoteDesktop")]
    [InlineData(UiaCaptureStatus.Unavailable, ChromiumClass, null, null, false, false, "unknownProcess")]
    [InlineData(UiaCaptureStatus.Empty, ChromiumClass, "Code", "xterm-helper-textarea", false, false, "integratedTerminal")]
    [InlineData(UiaCaptureStatus.Unavailable, "Notepad", "notepad", null, true, false, "uiaReadFailed")]
    [InlineData(UiaCaptureStatus.Empty, ChromiumClass, "Cursor", null, false, false, "unknownFocusInEditor")]
    [InlineData(UiaCaptureStatus.Empty, "Notepad", "notepad", null, false, false, "empty")]
    [InlineData(UiaCaptureStatus.Unavailable, "Notepad", "notepad", null, false, true, "unavailable")]
    [InlineData(UiaCaptureStatus.Empty, ChromiumClass, "Code", "inputarea", false, true, "emptyKnownEditor")]
    // Issue #20: WeChat's messages never show their selection to UI Automation; a failed read or a password field stays refused.
    [InlineData(UiaCaptureStatus.Empty, "Qt51517QWindowIcon", "Weixin", null, false, true, "emptyCopyOnlyApp")]
    [InlineData(UiaCaptureStatus.Empty, "Qt51517QWindowIcon", "WeChat", null, false, true, "emptyCopyOnlyApp")]
    [InlineData(UiaCaptureStatus.Unavailable, "Qt51517QWindowIcon", "Weixin", null, false, true, "unavailable")]
    [InlineData(UiaCaptureStatus.Empty, "Qt51517QWindowIcon", "Weixin", null, true, false, "uiaReadFailed")]
    [InlineData(UiaCaptureStatus.PasswordField, "Qt51517QWindowIcon", "Weixin", null, false, false, "passwordField")]
    public void Decide(
        UiaCaptureStatus status, string? windowClass, string? processName, string? hint, bool readFailed,
        bool allowed, string reason)
    {
        var decision = CaptureFallbackPolicy.Decide(status, windowClass, processName, hint, readFailed);

        Assert.Equal(new CaptureFallbackDecision(allowed, reason), decision);
    }

    // Issue #17: a keyboard select-all (Ctrl+A) in a browser may copy when UI Automation read the focused element and
    // found no selection (Empty), never when the read failed (nothing is known about the focus: a web terminal or a
    // password field could have it) or found no text pattern (a canvas, e.g. a web remote session), never in a password field or a terminal (here a web terminal's xterm.js
    // textarea), and never for another keyboard selection or outside a browser. Process names compare case-insensitively.
    [Theory]
    [InlineData(UiaCaptureStatus.Empty, "chrome", null, false, true, true, "browserSelectAll")]
    [InlineData(UiaCaptureStatus.Empty, "MSEdge", "RootWebArea", false, true, true, "browserSelectAll")]
    [InlineData(UiaCaptureStatus.Unavailable, "MSEdge", null, true, true, false, "uiaReadFailed")]
    [InlineData(UiaCaptureStatus.Unavailable, "chrome", null, false, true, false, "selectAllUnavailable")]
    [InlineData(UiaCaptureStatus.Unavailable, "chrome", null, true, false, false, "uiaReadFailed")]
    [InlineData(UiaCaptureStatus.Unavailable, "Code", "inputarea", true, true, false, "uiaReadFailed")]
    [InlineData(UiaCaptureStatus.Empty, "chrome", "xterm-helper-textarea", false, true, false, "integratedTerminal")]
    [InlineData(UiaCaptureStatus.PasswordField, "chrome", null, false, true, false, "passwordField")]
    public void DecideKeyboardSelectAll(
        UiaCaptureStatus status, string processName, string? hint, bool readFailed, bool selectAll, bool allowed, string reason)
    {
        var decision = CaptureFallbackPolicy.Decide(
            status, ChromiumClass, processName, hint, readFailed, keyboardSelectAll: selectAll, selectAllCopyAllowed: () => true);

        Assert.Equal(new CaptureFallbackDecision(allowed, reason), decision);
    }

    // Issue #17: the select-all copy runs only where the toolbar could show it (PresentationGate.AllowsSelectAllCopy,
    // passed lazily). A refusing gate, or none, leaves UI Automation's empty read with no copy ("copyGated").
    [Fact]
    public void BrowserSelectAllCopyGated()
    {
        Assert.Equal(new CaptureFallbackDecision(false, "copyGated"), CaptureFallbackPolicy.Decide(
            UiaCaptureStatus.Empty, ChromiumClass, "msedge", null, false, keyboardSelectAll: true, selectAllCopyAllowed: () => false));
        Assert.Equal(new CaptureFallbackDecision(false, "copyGated"), CaptureFallbackPolicy.Decide(
            UiaCaptureStatus.Empty, ChromiumClass, "msedge", null, false, keyboardSelectAll: true));
    }

    // Issue #17: the gate (up to 300 ms for the tab's host) is read at most once, and only when the copy is about to be
    // allowed: never when UI Automation captured, failed, found no text pattern or hit a refused target.
    [Theory]
    [InlineData(UiaCaptureStatus.Captured, "msedge", null, false, 0)]
    [InlineData(UiaCaptureStatus.Unavailable, "msedge", null, false, 0)]
    [InlineData(UiaCaptureStatus.Empty, "msedge", null, true, 0)]
    [InlineData(UiaCaptureStatus.Empty, "msedge", "xterm-helper-textarea", false, 0)]
    [InlineData(UiaCaptureStatus.PasswordField, "msedge", null, false, 0)]
    [InlineData(UiaCaptureStatus.Empty, "msedge", null, false, 1)]
    public void BrowserSelectAllGateIsLazy(UiaCaptureStatus status, string processName, string? hint, bool readFailed, int reads)
    {
        var calls = 0;

        CaptureFallbackPolicy.Decide(status, ChromiumClass, processName, hint, readFailed, keyboardSelectAll: true,
            selectAllCopyAllowed: () => ++calls > 0);

        Assert.Equal(reads, calls);
    }

    // Issue #17: a browser select-all's copy is never editable, so a read-only page never gets Replace or passes "Only
    // in editable text"; an editor drag's copy stays editable.
    [Fact]
    public void BrowserSelectAllCopyIsNotEditable()
    {
        Assert.False(SelectionCapture.CopyIsEditable(CaptureMode.Passive, browserSelectAll: true));
        Assert.True(SelectionCapture.CopyIsEditable(CaptureMode.Passive, browserSelectAll: false));
        // Issue #20: a WeChat message's copy is read-only.
        Assert.False(SelectionCapture.CopyIsEditable(CaptureMode.Passive, browserSelectAll: false, copyOnlyApp: true));
    }

    // The remote clients and terminals added after review: no synthetic key (copy or paste) ever reaches them.
    [Theory]
    [InlineData("msrdc", "remoteDesktop")]
    [InlineData("vmware-view", "remoteDesktop")]
    [InlineData("rustdesk", "remoteDesktop")]
    [InlineData("Moonlight", "remoteDesktop")]
    [InlineData("mRemoteNG", "remoteDesktop")]
    [InlineData("Termius", "console")]
    [InlineData("warp", "console")]
    public void UnsafeTargetReason(string processName, string reason) =>
        Assert.Equal(reason, CaptureFallbackPolicy.UnsafeTargetReason(ChromiumClass, processName, null));

    // Security: Paste back fails closed. An unknown editability pastes only in an allowlisted editable host (where the
    // editor rules still apply); an IDE that can host a terminal (JetBrains, Visual Studio) pastes only when UI
    // Automation says the focused element is editable.
    [Theory]
    [InlineData("SunAwtFrame", "idea64", null, null, "editabilityUnknown")]
    [InlineData("SunAwtFrame", "idea64", true, null, null)]
    [InlineData("Notepad", "notepad", null, null, null)]
    [InlineData(ChromiumClass, "Code", null, "inputarea", null)]
    public void PasteTargetRefusal(string windowClass, string processName, bool? isEditable, string? hint, string? reason) =>
        Assert.Equal(reason, PasteBack.TargetRefusal(new UiaPasteTarget(isEditable, hint), windowClass, processName));

    // Security: the Terminal Composer pastes into terminals (a terminal control has no value pattern), but never into a
    // password field, and everywhere else it refuses exactly what the toolbar's paste refuses.
    [Theory]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", null, null, false, null)]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", false, null, false, null)]
    [InlineData(ChromiumClass, "Code", null, "xterm-helper-textarea", false, null)]
    [InlineData("ConsoleWindowClass", "conhost", null, null, true, "passwordField")]
    [InlineData("SunAwtFrame", "idea64", null, null, false, "editabilityUnknown")]
    [InlineData("TscShellContainerClass", "mstsc", null, null, false, "remoteDesktop")]
    public void ComposePasteTargetRefusal(
        string windowClass, string processName, bool? isEditable, string? hint, bool isPassword, string? reason)
    {
        var target = new UiaPasteTarget(isEditable, hint, isPassword);

        Assert.Equal(reason, PasteBack.TargetRefusal(target, windowClass, processName, forCompose: true));
        if (CaptureFallbackPolicy.UnsafeTargetReason(windowClass, processName, hint) is not ("console" or "integratedTerminal"))
        {
            Assert.Equal(PasteBack.TargetRefusal(target, windowClass, processName), reason);
        }
    }

    // Security: the Emoji Picker types Unicode keys, harmless in a terminal, so it refuses only a password field and a
    // remote session; the toolbar's paste (default flags) still refuses the console.
    [Theory]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", false, true, null)]
    [InlineData("Notepad", "notepad", true, true, "passwordField")]
    [InlineData("TscShellContainerClass", "mstsc", false, true, "remoteDesktop")]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", false, false, "console")]
    public void EmojiTargetRefusal(string windowClass, string processName, bool isPassword, bool forEmoji, string? reason) =>
        Assert.Equal(reason, PasteBack.TargetRefusal(new UiaPasteTarget(null, null, isPassword), windowClass, processName, forEmoji: forEmoji));
}
