// Linux sidebar for the Settings window. Uno 7.0.22's NavigationView in a Left pane mode re-invalidates the root's layout
// on every frame on the desktop (Skia) targets (a bare NavigationView with two items reproduces it, X11 and Wayland, 100 %
// of a core; Top and LeftMinimal idle), so the window never settles and the page stays blank. The NavigationView is kept
// as the selection model the shared code-behind drives (MenuItems, SelectedItem, SelectionChanged) with its pane hidden,
// and the visible sidebar is a ListView that mirrors it.
// LINUX-PERMANENT: Uno 7.0.22 has no fixed stable release; drop this when a Uno release fixes the Left pane.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PopGuy.Shims
{
    internal static class LinuxSidebar
    {
        private const double PaneWidth = 160;

        /// <summary>Moves <paramref name="nav"/> next to a ListView that lists its menu items; call once, right after InitializeComponent.</summary>
        internal static void Install(NavigationView nav)
        {
            if (nav.Parent is not Panel host) return;
            var row = Grid.GetRow(nav);
            host.Children.Remove(nav);
            nav.PaneDisplayMode = NavigationViewPaneDisplayMode.Top;
            nav.IsPaneVisible = false;

            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                Padding = new Thickness(4, 8, 4, 8),
            };
            foreach (var item in nav.MenuItems.OfType<NavigationViewItem>())
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                if (item.Icon is FontIcon icon) line.Children.Add(new FontIcon { Glyph = icon.Glyph, FontSize = 16 });
                line.Children.Add(new TextBlock { Text = item.Content as string, VerticalAlignment = VerticalAlignment.Center });
                list.Items.Add(new ListViewItem { Content = line, Tag = item });
            }

            var syncing = false;
            void Mirror()
            {
                syncing = true;
                list.SelectedItem = list.Items.OfType<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, nav.SelectedItem));
                syncing = false;
            }

            list.SelectionChanged += (_, _) =>
            {
                if (syncing || list.SelectedItem is not ListViewItem { Tag: NavigationViewItem chosen }) return;
                if (!ReferenceEquals(nav.SelectedItem, chosen)) nav.SelectedItem = chosen;
            };
            nav.SelectionChanged += (_, _) => Mirror();

            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PaneWidth) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.Children.Add(list);
            Grid.SetColumn(nav, 1);
            layout.Children.Add(nav);
            Grid.SetRow(layout, row);
            host.Children.Add(layout);
            Mirror();
        }
    }
}
