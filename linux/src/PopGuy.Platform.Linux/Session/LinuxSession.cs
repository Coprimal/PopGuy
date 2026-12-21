using PopGuy.Linux.Core.Session;

namespace PopGuy.Platform.Session;

/// <summary>
/// The one place that knows the session kind. <see cref="Backend"/> is chosen once, lazily and thread-safely, from
/// <see cref="SessionDetector.Detect()"/>. Platform types call it and never branch on the session themselves.
/// </summary>
public static class LinuxSession
{
    private static readonly Lazy<SessionKind> LazyKind = new(SessionDetector.Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<ISessionBackend> LazyBackend = new(() => BackendFor(Kind), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The detected session kind, so Settings and onboarding can show the unsupported-session state.</summary>
    public static SessionKind Kind => LazyKind.Value;

    /// <summary>The backend of the current session.</summary>
    public static ISessionBackend Backend => LazyBackend.Value;

    /// <summary>
    /// The backend for <paramref name="kind"/>: X11 and GnomeWayland get their own; OtherWayland and Unsupported get
    /// the X11 backend against XWayland ($DISPLAY) in the no-helper tier, and never reach the Shell backend.
    /// </summary>
    public static ISessionBackend BackendFor(SessionKind kind) => kind switch
    {
        SessionKind.GnomeWayland => new ShellBackend(),
        _ => new X11Backend(),
    };
}
