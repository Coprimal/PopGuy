using PopGuy.Core.Composer;

namespace PopGuy.Composer;

// Linux twin of windows/src/PopGuy.App/Composer/EditorVariable.cs (HKCU\Environment: Windows-only).
// Same public API. LINUX-STUB: 16.3 (the shell-profile VISUAL block replaces this body).
internal static class EditorVariable
{
    public static EditorVariableStatus Status => EditorVariablePolicy.Classify(null);

    /// <summary>Not set up yet: false (refused or failed).</summary>
    public static bool Set(bool overwrite = false) => false;

    /// <summary>Nothing of ours is set: false (refused or failed).</summary>
    public static bool Remove() => false;
}
