using Microsoft.UI.Dispatching;
using PopGuy.Core.Composer;

namespace PopGuy.Composer;

/// <summary>Opaque id of one composer session (one popguy-edit connection that sent "open").</summary>
internal readonly record struct ComposerSession(long Id);

// Linux twin of windows/src/PopGuy.App/Composer/ComposerPipeServer.cs (named pipe, WindowsIdentity: Windows-only).
// Same public API. LINUX-STUB: 16.2 (the unix-socket server on ComposerEndpoint replaces this body).
internal sealed class ComposerPipeServer
{
    public ComposerPipeServer(DispatcherQueue dispatcher, Action<string> log)
    {
    }

#pragma warning disable CS0067 // Raised by the real server (16.2).
    public event Action<ComposerSession, string, string>? SessionOpened;

    public event Action<ComposerSession, bool>? SessionEnded;

    public event Action<ComposerSession, string, IReadOnlyList<CatalogItem>>? CatalogReceived;

    public event Action? BusyRejected;
#pragma warning restore CS0067

    /// <summary>Not listening yet: false, as when the pipe cannot be created.</summary>
    public bool Start() => false;

    public void Stop()
    {
    }

    public void Reply(ComposerSession session, ComposerMessage message)
    {
    }
}
