using PopGuy.Core.Settings;

namespace PopGuy.Linux.Core.Input;

/// <summary>
/// A stored shortcut (Windows virtual-key code + <see cref="ShortcutModifiers"/>, as settings.json keeps it) as X keysyms
/// and as the GNOME/GTK accelerator string global shortcuts use (<c>&lt;Control&gt;&lt;Alt&gt;&lt;Shift&gt;i</c>), and back.
/// Pure, no native calls; every method returns null or false for what it cannot map and never throws.
/// <para>
/// Letters (lower case keysym), digits, F1-F24, the editing and navigation keys and the keypad are mapped. The punctuation
/// (VK_OEM_*) keys take the character of a US keyboard, as Windows labels them (VK_OEM_1 is <c>semicolon</c>), so the
/// emoji picker's default Ctrl+; works; on another layout that character may sit on another key, like on Windows.
/// </para>
/// </summary>
public static class KeySymMap
{
    private const ShortcutModifiers Known =
        ShortcutModifiers.Alt | ShortcutModifiers.Control | ShortcutModifiers.Shift | ShortcutModifiers.Win;

    // Accelerator order and names (GTK tags).
    private static readonly (ShortcutModifiers Modifier, string Tag)[] Modifiers =
    [
        (ShortcutModifiers.Control, "Control"),
        (ShortcutModifiers.Alt, "Alt"),
        (ShortcutModifiers.Shift, "Shift"),
        (ShortcutModifiers.Win, "Super"),
    ];

    private static readonly (uint Vk, uint Keysym, string Name)[] Named =
    [
        (0x08, 0xFF08, "BackSpace"), (0x09, 0xFF09, "Tab"), (0x0D, 0xFF0D, "Return"), (0x13, 0xFF13, "Pause"),
        (0x1B, 0xFF1B, "Escape"), (0x20, 0x20, "space"), (0x21, 0xFF55, "Page_Up"), (0x22, 0xFF56, "Page_Down"),
        (0x23, 0xFF57, "End"), (0x24, 0xFF50, "Home"), (0x25, 0xFF51, "Left"), (0x26, 0xFF52, "Up"),
        (0x27, 0xFF53, "Right"), (0x28, 0xFF54, "Down"), (0x2C, 0xFF61, "Print"), (0x2D, 0xFF63, "Insert"),
        (0x2E, 0xFFFF, "Delete"), (0x6A, 0xFFAA, "KP_Multiply"), (0x6B, 0xFFAB, "KP_Add"),
        (0x6D, 0xFFAD, "KP_Subtract"), (0x6E, 0xFFAE, "KP_Decimal"), (0x6F, 0xFFAF, "KP_Divide"),
        (0x91, 0xFF14, "Scroll_Lock"),
        // VK_OEM_* as on a US keyboard.
        (0xBA, 0x3B, "semicolon"), (0xBB, 0x3D, "equal"), (0xBC, 0x2C, "comma"), (0xBD, 0x2D, "minus"),
        (0xBE, 0x2E, "period"), (0xBF, 0x2F, "slash"), (0xC0, 0x60, "grave"), (0xDB, 0x5B, "bracketleft"),
        (0xDC, 0x5C, "backslash"), (0xDD, 0x5D, "bracketright"), (0xDE, 0x27, "apostrophe"),
    ];

    private static readonly Dictionary<uint, (uint Keysym, string Name)> ByVk = BuildByVk();
    private static readonly Dictionary<uint, uint> VkByKeysym = ByVk.ToDictionary(p => p.Value.Keysym, p => p.Key);
    private static readonly Dictionary<string, uint> VkByName = ByVk.ToDictionary(p => p.Value.Name, p => p.Key, StringComparer.Ordinal);

    /// <summary>The X keysym of <paramref name="virtualKey"/>; null when it is unmapped.</summary>
    public static uint? ToKeysym(uint virtualKey) => ByVk.TryGetValue(virtualKey, out var key) ? key.Keysym : null;

    /// <summary>The virtual key of <paramref name="keysym"/>; null when it is not one this map produces.</summary>
    public static uint? FromKeysym(uint keysym) => VkByKeysym.TryGetValue(keysym, out var vk) ? vk : null;

    /// <summary>
    /// The accelerator, modifiers in the order Control, Alt, Shift, Super then the keysym name; null when the key is
    /// unmapped or <paramref name="modifiers"/> has a bit other than Alt, Control, Shift and Win.
    /// </summary>
    public static string? ToAccelerator(ShortcutModifiers modifiers, uint virtualKey)
    {
        if ((modifiers & ~Known) != 0) return null;
        if (!ByVk.TryGetValue(virtualKey, out var key)) return null;
        var text = "";
        foreach (var (modifier, tag) in Modifiers)
        {
            if ((modifiers & modifier) != 0) text += $"<{tag}>";
        }
        return text + key.Name;
    }

    /// <summary>
    /// Reads an accelerator <see cref="ToAccelerator"/> wrote (modifier tags in any order, each once, then a key name).
    /// False, with zeroed outputs, for anything else.
    /// </summary>
    public static bool TryParseAccelerator(string? accelerator, out ShortcutModifiers modifiers, out uint virtualKey)
    {
        modifiers = ShortcutModifiers.None;
        virtualKey = 0;
        if (string.IsNullOrEmpty(accelerator)) return false;
        var found = ShortcutModifiers.None;
        var rest = accelerator.AsSpan();
        while (rest.Length > 0 && rest[0] == '<')
        {
            var end = rest.IndexOf('>');
            if (end < 0) return false;
            var modifier = ModifierOf(rest[1..end]);
            if (modifier == ShortcutModifiers.None || (found & modifier) != 0) return false;
            found |= modifier;
            rest = rest[(end + 1)..];
        }
        if (!VkByName.TryGetValue(rest.ToString(), out var vk)) return false;
        modifiers = found;
        virtualKey = vk;
        return true;
    }

    // The XDG shortcuts form the GlobalShortcuts portal takes as preferred_trigger: CTRL+ALT+r.
    private static readonly (ShortcutModifiers Modifier, string Name)[] TriggerModifiers =
    [
        (ShortcutModifiers.Control, "CTRL"),
        (ShortcutModifiers.Alt, "ALT"),
        (ShortcutModifiers.Shift, "SHIFT"),
        (ShortcutModifiers.Win, "LOGO"),
    ];

    /// <summary>
    /// The XDG shortcuts trigger (the portal's <c>preferred_trigger</c>): modifiers CTRL, ALT, SHIFT, LOGO in that order,
    /// then the keysym name, joined by <c>+</c> (<c>CTRL+ALT+r</c>). Null in the same cases as <see cref="ToAccelerator"/>.
    /// </summary>
    public static string? ToTrigger(ShortcutModifiers modifiers, uint virtualKey)
    {
        if ((modifiers & ~Known) != 0) return null;
        if (!ByVk.TryGetValue(virtualKey, out var key)) return null;
        var text = "";
        foreach (var (modifier, name) in TriggerModifiers)
        {
            if ((modifiers & modifier) != 0) text += name + "+";
        }
        return text + key.Name;
    }

    /// <summary>Reads a trigger <see cref="ToTrigger"/> wrote. False, with zeroed outputs, for anything else.</summary>
    public static bool TryParseTrigger(string? trigger, out ShortcutModifiers modifiers, out uint virtualKey)
    {
        modifiers = ShortcutModifiers.None;
        virtualKey = 0;
        if (string.IsNullOrEmpty(trigger)) return false;
        var parts = trigger.Split('+');
        var found = ShortcutModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var index = Array.FindIndex(TriggerModifiers, m => m.Name == parts[i]);
            if (index < 0 || (found & TriggerModifiers[index].Modifier) != 0) return false;
            found |= TriggerModifiers[index].Modifier;
        }
        if (!VkByName.TryGetValue(parts[^1], out var vk)) return false;
        modifiers = found;
        virtualKey = vk;
        return true;
    }

    private static ShortcutModifiers ModifierOf(ReadOnlySpan<char> tag)
    {
        foreach (var (modifier, name) in Modifiers)
        {
            if (tag.SequenceEqual(name)) return modifier;
        }
        return ShortcutModifiers.None;
    }

    private static Dictionary<uint, (uint Keysym, string Name)> BuildByVk()
    {
        var map = new Dictionary<uint, (uint, string)>();
        for (uint c = 'A'; c <= 'Z'; c++) map[c] = (c - 'A' + 'a', ((char)(c - 'A' + 'a')).ToString());
        for (uint c = '0'; c <= '9'; c++) map[c] = (c, ((char)c).ToString());
        for (uint n = 0; n <= 9; n++) map[0x60 + n] = (0xFFB0 + n, $"KP_{n}");
        for (uint n = 1; n <= 24; n++) map[0x6F + n] = (0xFFBE + n - 1, $"F{n}");
        foreach (var (vk, keysym, name) in Named) map[vk] = (keysym, name);
        return map;
    }
}
