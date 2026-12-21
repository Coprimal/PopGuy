using System.Diagnostics;
using System.Drawing;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Capture;

/// <summary>How an accessibility read of the focused selection ended (the Windows API, over AT-SPI here).</summary>
public enum UiaCaptureStatus
{
    /// <summary>The focused element has a non-empty text selection.</summary>
    Captured,

    /// <summary>The focused element supports text selection, but nothing (or only white space) is selected.</summary>
    Empty,

    /// <summary>
    /// No text interface, no accessibility bus, no focused accessible known, or the read failed outright
    /// (<see cref="UiaSelection.ReadFailed"/>: no answer within the timeout).
    /// </summary>
    Unavailable,

    /// <summary>The focused element is a password field: nothing was read, and no fallback may copy from it.</summary>
    PasswordField,
}

/// <summary>What the cheap probe found, without reading any text.</summary>
public enum UiaProbeResult
{
    /// <summary>The focused element has a non-empty text selection.</summary>
    Present,

    /// <summary>The focused element has no selection (or is a password field, which is never read).</summary>
    Absent,

    /// <summary>No focused element, no text interface, an error, or no answer within the timeout.</summary>
    Inconclusive,
}

/// <summary>The focused element's selection, read through AT-SPI.</summary>
/// <param name="Status">How the read ended; <paramref name="Text"/> is empty unless <see cref="UiaCaptureStatus.Captured"/>.</param>
/// <param name="Text">The selected text (ranges joined with new lines), control characters removed.</param>
/// <param name="IsEditable">The element takes typing (the AT-SPI EDITABLE state), so a paste can replace the selection.</param>
/// <param name="SelectionRects">The selection's bounding rectangle in screen pixels, possibly empty.</param>
/// <param name="FocusedElementHint">The focused element's role label (never its name or text); null when unknown.</param>
/// <param name="IsTruncated">The selection was longer than 1,000,000 characters: <paramref name="Text"/> holds the first million.</param>
/// <param name="ReadFailed">
/// The read failed outright (always with <see cref="UiaCaptureStatus.Unavailable"/>): the focused application did not
/// answer in time. A missing accessibility bus or text interface is not a failure: the policy-allowed copy may follow.
/// </param>
public sealed record UiaSelection(
    UiaCaptureStatus Status,
    string Text,
    bool IsEditable,
    IReadOnlyList<Rectangle> SelectionRects,
    string? FocusedElementHint = null,
    bool IsTruncated = false,
    bool ReadFailed = false)
{
    internal static readonly UiaSelection Unavailable = new(UiaCaptureStatus.Unavailable, "", false, []);
    internal static readonly UiaSelection Failed = Unavailable with { ReadFailed = true };
    internal static readonly UiaSelection PasswordField = new(UiaCaptureStatus.PasswordField, "", false, []);
}

/// <summary>The focused element as a paste target, without its text.</summary>
/// <param name="IsEditable">True when AT-SPI says EDITABLE; false when read-only or a text element that is not editable; null when unknown.</param>
/// <param name="FocusedElementHint">As <see cref="UiaSelection.FocusedElementHint"/>; null when unknown.</param>
/// <param name="IsPassword">The focused element is a password field.</param>
public sealed record UiaPasteTarget(bool? IsEditable, string? FocusedElementHint, bool IsPassword = false)
{
    internal static readonly UiaPasteTarget Unknown = new(null, null);
}

/// <summary>
/// Reads the focused element's text selection through AT-SPI (<see cref="AtSpi"/>): the first capture path after
/// PRIMARY. Every member is synchronous, bounded by a timeout, never throws, and is "unavailable" when the
/// accessibility bus is not running. Password fields are never read.
/// </summary>
public static class UiaSelectionReader
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CaretTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>The most text a read returns (all ranges together); a longer selection is cut and marked truncated.</summary>
    internal const int MaxTextLength = AtSpi.MaxTextLength;

    /// <summary>
    /// Reads the focused selection and waits up to 1.5 s (then <see cref="UiaCaptureStatus.Unavailable"/> with
    /// <see cref="UiaSelection.ReadFailed"/>). Call it off the UI thread.
    /// </summary>
    public static UiaSelection ReadFocused()
    {
        var watch = Stopwatch.StartNew();
        var selection = Run(Timeout, UiaSelection.Failed, ReadCoreAsync, out var timedOut);
        WriteLog(timedOut
            ? $"atspi read: timed out after {watch.ElapsedMilliseconds} ms"
            : $"atspi read: {selection.Status}{(selection.ReadFailed ? ", read failed" : "")}, {watch.ElapsedMilliseconds} ms, "
                + $"{selection.Text.Length} chars{(selection.IsTruncated ? ", truncated" : "")}");
        return selection;
    }

    /// <summary>
    /// Whether the focused element has a selection, from the selection's offsets only (no text read).
    /// <see cref="UiaProbeResult.Inconclusive"/> after 500 ms. <paramref name="searchDocument"/> has no effect on
    /// Linux: the enclosing web page is not searched.
    /// </summary>
    public static UiaProbeResult Probe(bool searchDocument) =>
        Run(ProbeTimeout, UiaProbeResult.Inconclusive, ProbeCoreAsync, out _);

    /// <summary>The focused element as a paste target; <see cref="UiaPasteTarget.Unknown"/> after 500 ms or on an error.</summary>
    public static UiaPasteTarget ProbePasteTarget() =>
        Run(ProbeTimeout, UiaPasteTarget.Unknown, PasteTargetCoreAsync, out _);

    /// <summary>
    /// The caret in screen pixels (the character at the caret, else the one before it), for the Emoji Picker; null when
    /// unknown. <c>IsPassword</c>: the focused element is a password field (no caret is read then). (null, false)
    /// after 250 ms.
    /// </summary>
    public static (Rectangle? Caret, bool IsPassword) ReadCaret() =>
        Run(CaretTimeout, ((Rectangle?)null, false), ReadCaretCoreAsync, out _);

    /// <summary>
    /// Gets one line per <see cref="ReadFocused"/> (time, character count; never the text). Set by
    /// <see cref="SelectionPipeline"/> from the app's log.
    /// </summary>
    internal static volatile Action<string>? Log;

    private static void WriteLog(string message)
    {
        try
        {
            Log?.Invoke(message);
        }
        catch (Exception)
        {
            // Logging never fails a read.
        }
    }

    /// <summary>Runs <paramref name="read"/> and waits up to <paramref name="timeout"/>, then cancels it; never throws.</summary>
    private static T Run<T>(TimeSpan timeout, T onFailure, Func<CancellationToken, Task<T>> read, out bool timedOut)
    {
        timedOut = false;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var task = Task.Run(() => read(cts.Token));
            try
            {
                return task.WaitAsync(timeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                timedOut = true;
                cts.Cancel();
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                return onFailure;
            }
        }
        catch (Exception)
        {
            return onFailure;
        }
    }

    private static async Task<UiaSelection> ReadCoreAsync(CancellationToken ct)
    {
        var focus = await AtSpi.GetFocusedAsync(ct).ConfigureAwait(false);
        if (focus.Status == AtSpiStatus.Failed) return UiaSelection.Failed;
        if (focus.Element is not { } element) return UiaSelection.Unavailable;
        // Before any text is read: a password field's text never leaves it.
        if (element.IsPassword) return UiaSelection.PasswordField;
        var hint = AtSpiModel.RoleLabel(element.Role);
        if (!element.HasText) return UiaSelection.Unavailable with { FocusedElementHint = hint };

        var read = await AtSpi.ReadSelectionAsync(element, ct).ConfigureAwait(false);
        if (read is null) return UiaSelection.Failed with { FocusedElementHint = hint };
        if (read.HasEmbeddedObjects) return UiaSelection.Unavailable with { FocusedElementHint = hint };
        var text = string.Join("\n", read.Texts);
        return string.IsNullOrWhiteSpace(text)
            ? new UiaSelection(UiaCaptureStatus.Empty, "", element.IsEditable, read.Rects, hint)
            : new UiaSelection(UiaCaptureStatus.Captured, text, element.IsEditable, read.Rects, hint, read.Truncated);
    }

    private static async Task<UiaProbeResult> ProbeCoreAsync(CancellationToken ct)
    {
        var focus = await AtSpi.GetFocusedAsync(ct).ConfigureAwait(false);
        if (focus.Element is not { } element) return UiaProbeResult.Inconclusive;
        if (element.IsPassword) return UiaProbeResult.Absent;
        return await AtSpi.HasSelectionAsync(element, ct).ConfigureAwait(false) switch
        {
            true => UiaProbeResult.Present,
            false => UiaProbeResult.Absent,
            null => UiaProbeResult.Inconclusive,
        };
    }

    private static async Task<UiaPasteTarget> PasteTargetCoreAsync(CancellationToken ct)
    {
        var focus = await AtSpi.GetFocusedAsync(ct).ConfigureAwait(false);
        if (focus.Element is not { } element) return UiaPasteTarget.Unknown;
        var hint = AtSpiModel.RoleLabel(element.Role);
        if (element.IsPassword) return new(false, hint, IsPassword: true);
        if (element.IsEditable) return new(true, hint);
        // A text element that says it is not editable is a read-only target; anything else is unknown (an app that is
        // not on the accessibility bus says nothing, and AT-SPI is not the only editable signal).
        return new(element.HasText ? false : null, hint);
    }

    private static async Task<(Rectangle? Caret, bool IsPassword)> ReadCaretCoreAsync(CancellationToken ct)
    {
        var focus = await AtSpi.GetFocusedAsync(ct).ConfigureAwait(false);
        if (focus.Element is not { } element) return (null, false);
        if (element.IsPassword) return (null, true);
        return (await AtSpi.ReadCaretAsync(element, ct).ConfigureAwait(false), false);
    }
}
