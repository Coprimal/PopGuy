namespace PopGuy.Linux.Core.Windowing;

/// <summary>
/// Pure geometry for PopGuy's own X windows, in X px and without X11: which monitor a point belongs to, the work area of a
/// monitor, popup placement next to an anchor and the frame around a client rectangle.
/// </summary>
public static class WindowMath
{
    /// <summary>
    /// The index of the rectangle that contains <paramref name="point"/> (the first one), else of the nearest one; -1 when
    /// <paramref name="rects"/> is empty.
    /// </summary>
    public static int NearestRect(IReadOnlyList<XRect> rects, XPoint point)
    {
        var best = -1;
        var bestDistance = long.MaxValue;
        for (var i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            var dx = point.X < r.X ? r.X - point.X : point.X >= r.X + r.Width ? point.X - (r.X + r.Width - 1) : 0;
            var dy = point.Y < r.Y ? r.Y - point.Y : point.Y >= r.Y + r.Height ? point.Y - (r.Y + r.Height - 1) : 0;
            var distance = (long)dx * dx + (long)dy * dy;
            if (distance == 0) return i;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// The work area of <paramref name="monitor"/>: the monitor intersected with the EWMH work area (_NET_WORKAREA, one
    /// rectangle for the whole desktop). The whole monitor when the window manager sets none or the two do not overlap.
    /// </summary>
    public static XRect WorkAreaOf(XRect monitor, XRect? netWorkArea)
    {
        if (netWorkArea is not { } w) return monitor;
        var left = Math.Max(monitor.X, w.X);
        var top = Math.Max(monitor.Y, w.Y);
        var right = Math.Min(monitor.X + monitor.Width, w.X + w.Width);
        var bottom = Math.Min(monitor.Y + monitor.Height, w.Y + w.Height);
        return right > left && bottom > top ? new XRect(left, top, right - left, bottom - top) : monitor;
    }

    /// <summary>Moves <paramref name="rect"/> inside <paramref name="area"/>; shrinks it first when it is larger.</summary>
    public static XRect Clamp(XRect rect, XRect area)
    {
        var width = Math.Min(rect.Width, area.Width);
        var height = Math.Min(rect.Height, area.Height);
        var x = Math.Clamp(rect.X, area.X, area.X + area.Width - width);
        var y = Math.Clamp(rect.Y, area.Y, area.Y + area.Height - height);
        return new XRect(x, y, width, height);
    }

    /// <summary>
    /// A popup (tooltip, menu) of <paramref name="width"/> x <paramref name="height"/> next to <paramref name="anchor"/>:
    /// below it (above when <paramref name="preferBelow"/> is false), on the other side when that side does not fit and
    /// the other one does, left edges aligned, always clamped into <paramref name="area"/>. It never covers the anchor
    /// unless neither side fits.
    /// </summary>
    public static XRect PlacePopup(XRect anchor, int width, int height, XRect area, bool preferBelow = true)
    {
        var below = anchor.Y + anchor.Height;
        var above = anchor.Y - height;
        var belowFits = below + height <= area.Y + area.Height;
        var aboveFits = above >= area.Y;
        var useBelow = preferBelow ? belowFits || !aboveFits : !aboveFits && belowFits;
        return Clamp(new XRect(anchor.X, useBelow ? below : above, width, height), area);
    }

    /// <summary>
    /// The client rectangle of a popup whose client is <paramref name="width"/> x <paramref name="height"/> and whose frame
    /// is that grown by the extents (left, right, top, bottom): the frame is placed next to <paramref name="anchor"/>
    /// (<see cref="PlacePopup"/>, so it flips above when the frame does not fit below) and the client sits inside it.
    /// </summary>
    public static XRect PlacePopupClient(XRect anchor, int width, int height, (int Left, int Right, int Top, int Bottom) frame, XRect area, bool preferBelow = true)
    {
        var outer = PlacePopup(anchor, width + frame.Left + frame.Right, height + frame.Top + frame.Bottom, area, preferBelow);
        return new XRect(outer.X + frame.Left, outer.Y + frame.Top, Math.Max(0, outer.Width - frame.Left - frame.Right), Math.Max(0, outer.Height - frame.Top - frame.Bottom));
    }

    /// <summary>The frame around a client rectangle: the client grown by the _NET_FRAME_EXTENTS (left, right, top, bottom).</summary>
    public static XRect Outer(XRect client, int left, int right, int top, int bottom) =>
        new(client.X - left, client.Y - top, client.Width + left + right, client.Height + top + bottom);
}
