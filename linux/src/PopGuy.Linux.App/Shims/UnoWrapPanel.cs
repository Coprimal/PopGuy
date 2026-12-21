// LINUX: Uno 7.0's VariableSizedWrapGrid throws IndexOutOfRangeException while it measures more than 50 lines (its
// occupancy map indexes the second 50-column block with the unshifted column). In a vertical ScrollViewer every item
// is a possible line, so the icon picker's 197 symbols never measure and its flyout opens empty. This panel lays the
// same fixed-size cells out row by row in the grid's place.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace PopGuy.Shims;

internal sealed partial class UnoWrapPanel : Panel
{
    private double _itemWidth;
    private double _itemHeight;

    /// <summary>Puts a wrap panel with <paramref name="grid"/>'s cell size and margin in <paramref name="host"/>, in its place.</summary>
    public static UnoWrapPanel Replace(VariableSizedWrapGrid grid, ScrollViewer host)
    {
        var panel = new UnoWrapPanel { _itemWidth = grid.ItemWidth, _itemHeight = grid.ItemHeight, Margin = grid.Margin };
        host.Content = panel;
        return panel;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var perLine = PerLine(availableSize.Width);
        foreach (var child in Children) child.Measure(new Size(_itemWidth, _itemHeight));
        var count = Children.Count;
        var lines = (count + perLine - 1) / perLine;
        return new Size(Math.Min(count, perLine) * _itemWidth, lines * _itemHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var perLine = PerLine(finalSize.Width);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i % perLine * _itemWidth, i / perLine * _itemHeight, _itemWidth, _itemHeight));
        return finalSize;
    }

    private int PerLine(double width) =>
        double.IsInfinity(width) ? Math.Max(1, Children.Count) : Math.Max(1, (int)(width / _itemWidth));
}
