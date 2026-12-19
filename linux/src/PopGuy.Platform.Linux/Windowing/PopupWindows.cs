using System.Drawing;
using PopGuy.Linux.Core.Windowing;

namespace PopGuy.Platform.Windowing;

/// <summary>
/// Tooltips and menus that must reach outside the toolbar's card: spike 2.2 decision (ii), separate small non-activating
/// X windows with the toolbar's window recipe, each positioned on screen by this class, never an oversize shaped window
/// (Mutter clamps an oversize window's position, and the input region would have to change on every open and close).
/// The popup's window is a normal Uno window the caller creates (its XID is <c>popup</c>); this class styles it, tracks
/// it as owned by the toolbar (<see cref="ToolbarWindowStyle.IsToolbarOrOwned"/> is then true for it), places it in
/// work-area bounds and hides or shows it. Popups never take the focus. Create each popup window once and reuse it:
/// creating one costs about 200 ms and the cost rises after a dozen windows. Rectangles are X pixels. Any thread.
/// </summary>
public static class PopupWindows
{
    /// <summary>
    /// Applies the recipe to <paramref name="popup"/> (before its first map) and records it as owned by <paramref name="owner"/>
    /// (the toolbar's XID). False when the window is gone.
    /// </summary>
    public static bool Prepare(nint owner, nint popup)
    {
        if (!X11Windows.ApplyRecipe(popup)) return false;
        X11Windows.RegisterOwned(owner, popup);
        return true;
    }

    /// <summary>
    /// Where a popup of <paramref name="size"/> goes next to <paramref name="anchor"/> (below it, or above when it does not
    /// fit), inside the work area of the anchor's monitor. Empty size when nothing can be placed.
    /// </summary>
    public static Rectangle Position(Rectangle anchor, Size size, bool preferBelow = true)
    {
        if (size.Width <= 0 || size.Height <= 0) return Rectangle.Empty;
        var area = MonitorInfo.WorkArea(new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2));
        if (area.IsEmpty) return new Rectangle(anchor.X, anchor.Bottom, size.Width, size.Height);
        var placed = WindowMath.PlacePopup(
            new XRect(anchor.X, anchor.Y, anchor.Width, anchor.Height), size.Width, size.Height,
            new XRect(area.X, area.Y, area.Width, area.Height), preferBelow);
        return new Rectangle(placed.X, placed.Y, placed.Width, placed.Height);
    }

    /// <summary>
    /// Places <paramref name="popup"/> so its client is exactly <paramref name="size"/> (WM_NORMAL_HINTS min = max = size)
    /// and its frame (client + _NET_FRAME_EXTENTS, as far as known) sits next to <paramref name="anchor"/>: below, else
    /// above, never over it. Returns the client rectangle it went to (empty on failure). The extents are only known once
    /// the window manager has framed the window: <see cref="Settle"/> re-places once when they, or the size, differ.
    /// </summary>
    public static Rectangle Place(nint popup, Rectangle anchor, Size size, bool preferBelow = true)
    {
        X11Windows.SetFixedSize(popup, size.Width, size.Height);
        var bounds = PositionClient(anchor, size, X11Windows.FrameExtents(popup), preferBelow);
        return !bounds.IsEmpty && ToolbarWindowStyle.SetBounds(popup, bounds) ? bounds : Rectangle.Empty;
    }

    /// <summary>
    /// Reads the popup's real client size and frame extents and, when they differ from what <see cref="Place"/> assumed
    /// (<paramref name="placed"/>), places it again from the real ones, once. Returns the actual client rectangle, the
    /// frame extents it was placed with and whether it was re-placed.
    /// </summary>
    public static (Rectangle Client, (int Left, int Right, int Top, int Bottom) Extents, bool Replaced) Settle(
        nint popup, Rectangle anchor, Size size, Rectangle placed, (int, int, int, int) assumedExtents, bool preferBelow = true)
    {
        var extents = X11Windows.FrameExtents(popup);
        var client = X11Windows.ClientRect(popup) is { } c ? new Rectangle(c.X, c.Y, c.Width, c.Height) : Rectangle.Empty;
        var replaced = false;
        if (!client.IsEmpty && (extents != assumedExtents || client.Size != size))
        {
            var again = PositionClient(anchor, size, extents, preferBelow);
            if (!again.IsEmpty && again != client)
            {
                X11Windows.SetFixedSize(popup, size.Width, size.Height);
                replaced = ToolbarWindowStyle.SetBounds(popup, again);
                if (replaced && X11Windows.ClientRect(popup) is { } c2) client = new Rectangle(c2.X, c2.Y, c2.Width, c2.Height);
            }
        }
        return (client, extents, replaced);
    }

    private static Rectangle PositionClient(Rectangle anchor, Size size, (int Left, int Right, int Top, int Bottom) extents, bool preferBelow)
    {
        if (size.Width <= 0 || size.Height <= 0) return Rectangle.Empty;
        var area = MonitorInfo.WorkArea(new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2));
        if (area.IsEmpty) return new Rectangle(anchor.X + extents.Left, anchor.Bottom + extents.Top, size.Width, size.Height);
        var placed = WindowMath.PlacePopupClient(
            new XRect(anchor.X, anchor.Y, anchor.Width, anchor.Height), size.Width, size.Height, extents,
            new XRect(area.X, area.Y, area.Width, area.Height), preferBelow);
        return new Rectangle(placed.X, placed.Y, placed.Width, placed.Height);
    }

    /// <summary>Shows a popup that <see cref="Hide"/> hid (its first show is the Uno window's own). False when it was not hidden.</summary>
    public static bool Show(nint popup) => X11Windows.Show(popup);

    /// <summary>Hides a popup for reuse (never unmaps it under XWayland: popups are click-only windows).</summary>
    public static bool Hide(nint popup) => X11Windows.Hide(popup);

    /// <summary>Forgets a popup whose window is closed.</summary>
    public static void Close(nint popup) => X11Windows.Forget(popup);
}
