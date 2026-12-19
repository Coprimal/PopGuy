using PopGuy.Platform.Session;

namespace PopGuy.Platform.Windowing;

/// <summary>
/// The time-of-use check before PopGuy synthesizes keys: a capture or paste picks its source window first, then waits,
/// and the user may switch windows meanwhile. Keys meant for the source must never reach the new focused window.
/// Any thread.
/// </summary>
public static class ForegroundGuard
{
    /// <summary>True while <paramref name="source"/> (not 0) is still the focused window.</summary>
    public static bool IsStill(nint source) => source != 0 && LinuxSession.Backend.FocusedWindow() == source;
}
