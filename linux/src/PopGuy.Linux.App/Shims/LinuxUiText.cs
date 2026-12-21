// Linux wording for the shared pages: strings written for Windows are replaced after the page is built (the shared XAML
// and code-behind keep their Windows text), plus the pieces the Onboarding, General and Triggers pages share for the
// GNOME Shell helper state. Phase 19 adds more table rows.
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PopGuy.Linux.Core.Session;
using PopGuy.Platform.Session;
using PopGuy.Platform.SystemServices;

namespace PopGuy.Shims
{
    internal static class LinuxUiText
    {
        internal const string UnsupportedSession = "Unsupported session: choose Ubuntu on Xorg at login";

        /// <summary>Exact Windows text to its Linux text (TextBlock.Text and a ContentControl's string Content).</summary>
        private static readonly Dictionary<string, string> Replacements = new(StringComparer.Ordinal)
        {
            ["PopGuy reads the text you select through Windows UI Automation. When an app doesn't share its selection, "
                + "PopGuy copies it for a moment and puts your clipboard back right after."] =
                "PopGuy reads the text you select through the desktop's accessibility service. When an app doesn't share its "
                + "selection, PopGuy copies it for a moment and puts your clipboard back right after.",
        };

        /// <summary>Exact text to hide, with how many parents up the element to collapse (the card around a note).</summary>
        private static readonly Dictionary<string, int> Hidden = new(StringComparer.Ordinal)
        {
            ["Apps running as administrator are out of reach: Windows doesn't let PopGuy read their text or paste into "
                + "them. Run those apps without administrator rights to use PopGuy there."] = 3,
        };

        /// <summary>Walks the visual tree under <paramref name="root"/> once, replacing and hiding by the tables.</summary>
        internal static void Apply(FrameworkElement root) => Walk(root);

        private static void Walk(DependencyObject node)
        {
            switch (node)
            {
                case TextBlock { Text: { Length: > 0 } text } block:
                    if (Hide(block, text)) return;
                    if (Replacements.TryGetValue(text, out var replaced)) block.Text = replaced;
                    break;
                case ContentControl { Content: string { Length: > 0 } content } control:
                    if (Hide(control, content)) return;
                    if (Replacements.TryGetValue(content, out var replacedContent)) control.Content = replacedContent;
                    break;
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i));
        }

        private static bool Hide(FrameworkElement element, string text)
        {
            if (!Hidden.TryGetValue(text, out var levels)) return false;
            DependencyObject target = element;
            for (var i = 0; i < levels && VisualTreeHelper.GetParent(target) is { } parent; i++) target = parent;
            ((UIElement)target).Visibility = Visibility.Collapsed;
            return true;
        }

        /// <summary>The GNOME Shell helper state in words; the unsupported text is the same everywhere.</summary>
        internal static string HelperStateText(ShellHelperState state) => state switch
        {
            ShellHelperState.Checking => "Checking the GNOME Shell helper...",
            ShellHelperState.UnsupportedShell => UnsupportedSession,
            ShellHelperState.NotInstalled => "Not installed",
            ShellHelperState.UserExtensionsOff => "Installed, but GNOME's user extensions are turned off",
            ShellHelperState.Disabled => "Installed, not enabled",
            ShellHelperState.NeedsRelogin => "Enabled: log out and back in to load it",
            _ => "Running",
        };

        /// <summary>Whether the session has a helper state to show (everything but X11, which needs nothing extra).</summary>
        internal static bool ShowsHelper => LinuxSession.Kind != SessionKind.X11;

        /// <summary>
        /// Calls <paramref name="show"/> now and at every helper state change (on <paramref name="queue"/>'s thread: the
        /// change is raised on a background thread), after a fresh probe. Returns the call that stops it.
        /// </summary>
        internal static Action TrackHelper(DispatcherQueue queue, Action<ShellHelperState> show)
        {
            void OnChanged(ShellHelperState state) => queue.TryEnqueue(() => show(state));
            ShellHelper.StateChanged += OnChanged;
            show(ShellHelper.State);
            _ = ShellHelper.RefreshAsync();
            return () => ShellHelper.StateChanged -= OnChanged;
        }

        /// <summary>A Settings card with the helper's state in words (General).</summary>
        internal static SettingsCard HelperStatusCard(out TextBlock status)
        {
            status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            return new SettingsCard { Header = "GNOME Shell helper", Description = status };
        }

        /// <summary>A Settings card with a short wrapped note (Triggers).</summary>
        internal static SettingsCard NoteCard(string header, string text) =>
            new() { Header = header, Description = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
    }
}
