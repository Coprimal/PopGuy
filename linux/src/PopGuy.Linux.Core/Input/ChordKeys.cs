namespace PopGuy.Linux.Core.Input;

/// <summary>The X keysyms a <see cref="KeyChord"/> needs: modifiers (pressed in order, released in reverse) and the final key.</summary>
public sealed record ChordKeys(IReadOnlyList<uint> Modifiers, uint Key)
{
    public const uint ControlL = 0xFFE3;
    public const uint ControlR = 0xFFE4;
    public const uint ShiftL = 0xFFE1;
    public const uint ShiftR = 0xFFE2;
    public const uint AltL = 0xFFE9;
    public const uint AltR = 0xFFEA;
    public const uint SuperL = 0xFFEB;
    public const uint SuperR = 0xFFEC;
    public const uint IsoLevel3Shift = 0xFE03;
    public const uint LatinC = 0x63;
    public const uint LatinV = 0x76;
    public const uint Return = 0xFF0D;
    public const uint Insert = 0xFF63;

    /// <summary>Every modifier key a hotkey may still hold (both sides, AltGr): released before a chord, so Ctrl+Alt+V never reaches the app as Ctrl+V.</summary>
    public static IReadOnlyList<uint> HeldModifierCandidates { get; } =
        [ControlL, ControlR, ShiftL, ShiftR, AltL, AltR, SuperL, SuperR, IsoLevel3Shift];

    /// <summary>The keysyms for <paramref name="chord"/>; throws for a value that is not a defined chord.</summary>
    public static ChordKeys For(KeyChord chord) => chord switch
    {
        KeyChord.CtrlC => new([ControlL], LatinC),
        KeyChord.CtrlV => new([ControlL], LatinV),
        KeyChord.CtrlShiftV => new([ControlL, ShiftL], LatinV),
        KeyChord.Enter => new([], Return),
        KeyChord.ShiftInsert => new([ShiftL], Insert),
        _ => throw new ArgumentOutOfRangeException(nameof(chord), chord, null),
    };
}
