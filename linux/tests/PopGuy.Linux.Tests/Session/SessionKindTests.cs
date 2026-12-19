using PopGuy.Linux.Core.Session;

namespace PopGuy.Linux.Tests.Session;

public class SessionKindTests
{
    private static SessionKind Detect(params (string Key, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Key, v => v.Value);
        return SessionDetector.Detect(name => map.GetValueOrDefault(name));
    }

    [Fact]
    public void X11Session() =>
        Assert.Equal(SessionKind.X11, Detect(("XDG_SESSION_TYPE", "x11"), ("DISPLAY", ":0")));

    [Fact]
    public void UnsetTypeWithDisplayIsX11() =>
        Assert.Equal(SessionKind.X11, Detect(("DISPLAY", ":0")));

    [Fact]
    public void GnomeWayland() =>
        Assert.Equal(SessionKind.GnomeWayland, Detect(
            ("XDG_SESSION_TYPE", "wayland"), ("WAYLAND_DISPLAY", "wayland-0"), ("XDG_CURRENT_DESKTOP", "ubuntu:GNOME")));

    [Fact]
    public void GnomeMatchIsCaseInsensitive() =>
        Assert.Equal(SessionKind.GnomeWayland, Detect(("WAYLAND_DISPLAY", "wayland-0"), ("XDG_CURRENT_DESKTOP", "gnome")));

    [Fact]
    public void OtherWayland() =>
        Assert.Equal(SessionKind.OtherWayland, Detect(
            ("XDG_SESSION_TYPE", "wayland"), ("XDG_CURRENT_DESKTOP", "KDE")));

    [Fact]
    public void NothingIsUnsupported() =>
        Assert.Equal(SessionKind.Unsupported, Detect());
}
