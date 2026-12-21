// Linux shims: a key handled in PreviewKeyDown must not reach a text box's own editing. On Windows a handled
// PreviewKeyDown stops the TextBox or RichEditBox from processing the key. Uno 7.0 still raises KeyDown with the same
// (handled) args and its text boxes edit in a post-KeyDown step that ignores Handled: Enter that sends a prompt also
// inserts a line break, Backspace that ends a Markdown list also deletes the line break before it, and Ctrl+Z undoes twice.
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace PopGuy.Shims;

internal static class UnoKeyInput
{
    private static readonly FieldInfo? KeyField = BackingField("Key");
    private static readonly FieldInfo? UnicodeKeyField = BackingField("UnicodeKey");

    /// <summary>
    /// After <paramref name="box"/>'s PreviewKeyDown handlers (register it after them): a key one of them handled is
    /// blanked (no key, no character), so the box's post-KeyDown editing has nothing to type, delete or undo.
    /// </summary>
    public static void StopTextInputWhenHandled(UIElement box) =>
        box.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), handledEventsToo: true);

    private static void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.Handled || KeyField is null || UnicodeKeyField is null) return;
        KeyField.SetValue(e, VirtualKey.None);
        UnicodeKeyField.SetValue(e, null);
    }

    private static FieldInfo? BackingField(string property) =>
        typeof(KeyRoutedEventArgs).GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
}
