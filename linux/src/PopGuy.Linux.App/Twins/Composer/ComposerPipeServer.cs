using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Microsoft.UI.Dispatching;
using PopGuy.Core.Composer;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Composer;

/// <summary>Opaque id of one composer session (one popguy-edit connection that sent "open").</summary>
internal readonly record struct ComposerSession(long Id);

/// <summary>
/// Linux twin of windows/src/PopGuy.App/Composer/ComposerPipeServer.cs (named pipe, WindowsIdentity: Windows-only); same
/// public API and message flow. Terminal Composer server: listens on the Unix socket of <see cref="ComposerEndpoint"/>
/// (a private per-user folder, mode 0600) for popguy-edit, which sends one "open" line and waits for one reply line;
/// after a "done" reply it sends "written" once the file is written. Before the reply it may send one "catalog" line
/// (its commands and skills, for the composer's suggestions). Every accepted connection is checked with SO_PEERCRED
/// (<see cref="ComposerEndpoint.PeerIsSameUser"/>) and closed without a reply when its peer is another user. One composer
/// session is active at a time: a second "open" is answered "busy" and closed; one accept loop always listens, also
/// while a session is open. Socket I/O runs on the thread pool; the events are raised on the UI thread, in the order they
/// happened. UNTRUSTED DATA: the prompt text is never logged, only lengths and states.
/// </summary>
internal sealed class ComposerPipeServer(DispatcherQueue dispatcher, Action<string> log)
{
    /// <summary>How long one reply may wait for a client that does not read.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    private const int Backlog = 8;
    private const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private sealed class Connection(Socket socket, long id)
    {
        public Socket Socket { get; } = socket;
        public long Id { get; } = id;
        // Guarded by _gate.
        public bool Replied { get; set; }
        /// <summary>The reply was "done", so a "written" line marks the session delivered.</summary>
        public bool AwaitsWritten { get; set; }
        public bool Delivered { get; set; }
        /// <summary>The session's catalog was raised: later ones are ignored.</summary>
        public bool CatalogRaised { get; set; }
    }

    private readonly Lock _gate = new();
    // Guarded by _gate.
    private CancellationTokenSource? _run;
    private Socket? _listening;
    private string? _socketPath;
    private readonly HashSet<Connection> _connections = [];
    private Connection? _active;
    private long _nextId = 1;

    /// <summary>A client opened a session (its text and file name). Answer it once with <see cref="Reply"/>. UI thread.</summary>
    public event Action<ComposerSession, string, string>? SessionOpened;

    /// <summary>
    /// The session's connection closed: the client exited (also after a "done" reply), failed, the server closed it
    /// after a "cancel", "busy" or "error" reply, or the server stopped. <c>delivered</c> is true only when the client
    /// sent "written" after a "done" reply. Raised exactly once for every session announced by
    /// <see cref="SessionOpened"/>; afterwards replies to it are ignored. UI thread.
    /// </summary>
    public event Action<ComposerSession, bool>? SessionEnded;

    /// <summary>
    /// The active session's client sent its catalog (agent and items) before the reply. Raised at most once per session,
    /// between its <see cref="SessionOpened"/> and <see cref="SessionEnded"/>. UI thread.
    /// </summary>
    public event Action<ComposerSession, string, IReadOnlyList<CatalogItem>>? CatalogReceived;

    /// <summary>A second "open" arrived while a session was active; the server answers "busy" and closes it. UI thread.</summary>
    public event Action? BusyRejected;

    /// <summary>
    /// Starts listening. Returns false (and logs why) when the socket cannot be created. Does nothing while already
    /// listening.
    /// </summary>
    public bool Start()
    {
        if (!OperatingSystem.IsLinux()) return false;
        lock (_gate)
        {
            if (_run is not null) return true;
            Socket listener;
            string path;
            try
            {
                path = ComposerEndpoint.PreparePath();
                if (!RemoveStaleSocket(path))
                {
                    log("composer: cannot listen, the socket path is taken by something that is not our socket");
                    return false;
                }
                listener = Bind(path);
            }
            catch (ComposerEndpointException e)
            {
                log($"composer: cannot listen, {e.Error}");
                return false;
            }
            catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException)
            {
                log($"composer: cannot listen, {e.GetType().Name}");
                return false;
            }
            _run = new CancellationTokenSource();
            _listening = listener;
            _socketPath = path;
            var token = _run.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, token));
            log("composer: listening");
            return true;
        }
    }

    /// <summary>
    /// Stops listening, removes the socket file and closes every connection (ending the active session, not delivered).
    /// Safe to call twice; <see cref="Start"/> may be called again afterwards.
    /// </summary>
    public void Stop()
    {
        var sockets = new List<Socket>();
        string? path;
        lock (_gate)
        {
            if (_run is null) return;
            _run.Cancel();
            _run.Dispose();
            _run = null;
            if (_listening is not null) sockets.Add(_listening);
            _listening = null;
            path = _socketPath;
            _socketPath = null;
            foreach (var connection in _connections.ToList())
                if (EndLocked(connection)) sockets.Add(connection.Socket);
            log("composer: stopped");
        }
        foreach (var socket in sockets) socket.Dispose();
        if (path is not null) Unlink(path);
    }

    /// <summary>
    /// Sends the one reply of <paramref name="session"/>. After <see cref="ComposerMessage.Done"/> the connection stays
    /// open until the client exits; after Cancel, Busy or Error the server closes it. Either way the end is reported by
    /// <see cref="SessionEnded"/>. Replies to an ended session, second replies, and Open or Written are ignored.
    /// </summary>
    public void Reply(ComposerSession session, ComposerMessage message)
    {
        bool closeAfter;
        switch (message)
        {
            case ComposerMessage.Done: closeAfter = false; break;
            case ComposerMessage.Cancel or ComposerMessage.Busy or ComposerMessage.Error: closeAfter = true; break;
            default:
                log("composer: open and written are not replies");
                return;
        }
        Connection connection;
        lock (_gate)
        {
            if (_active is not { } active || active.Id != session.Id || active.Replied)
            {
                log("composer: ignored a reply to an ended or answered session");
                return;
            }
            active.Replied = true;
            active.AwaitsWritten = !closeAfter;
            connection = active;
        }
        _ = Task.Run(() => SendAsync(connection, message, closeAfter));
    }

    /// <summary>
    /// A leftover socket file of a crashed run is removed before bind, only when it is a socket this user owns (never
    /// followed through a link). Anything else at the path is refused: false.
    /// </summary>
    private static bool RemoveStaleSocket(string path)
    {
        var state = PathStat.Lstat(path);
        if (state.Kind == PathKind.Missing) return true;
        if (state.Kind != PathKind.Socket || !state.OwnedByCurrentUser) return false;
        File.Delete(path);
        return true;
    }

    [SupportedOSPlatform("linux")]
    private static Socket Bind(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            // The folder is private to the user (0700), so no other user can connect in the moment before this.
            File.SetUnixFileMode(path, SocketMode);
            socket.Listen(Backlog);
            return socket;
        }
        catch
        {
            socket.Dispose();
            Unlink(path);
            throw;
        }
    }

    private static void Unlink(string path)
    {
        try
        {
            if (PathStat.Lstat(path).Kind == PathKind.Socket) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The folder is gone or not ours any more: nothing left to remove.
        }
    }

    /// <summary>Waits for clients on the one listening socket. A peer of another user is closed at once, without a reply.</summary>
    private async Task AcceptLoopAsync(Socket listening, CancellationToken token)
    {
        while (true)
        {
            Socket accepted;
            try
            {
                accepted = await listening.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                if (token.IsCancellationRequested) return;
                // A client that connected and left at once: keep listening. A listener that failed otherwise is gone.
                log($"composer: a connection failed, {e.GetType().Name}");
                if (e is not SocketException { SocketErrorCode: SocketError.ConnectionAborted or SocketError.Interrupted }) return;
                continue;
            }

            var same = OperatingSystem.IsLinux() && ComposerEndpoint.PeerIsSameUser(accepted);
            Probe("peer", ("ok", same));
            if (!same)
            {
                log("composer: closed a connection from another user");
                accepted.Dispose();
                continue;
            }

            Connection? connection = null;
            lock (_gate)
            {
                // Stop already disposed `listening`.
                if (!token.IsCancellationRequested)
                {
                    connection = new Connection(accepted, _nextId++);
                    _connections.Add(connection);
                }
            }
            if (connection is null)
            {
                accepted.Dispose();
                return;
            }
            _ = RunConnectionAsync(connection);
        }
    }

    /// <summary>
    /// Reads "\n"-framed lines, capped at <see cref="ComposerMessage.MaxLineBytes"/>. The first line must be "open";
    /// afterwards only "written" (after a "done" reply) and the first "catalog" (before the reply) matter and the rest,
    /// lines that fail to decode included, is ignored. Ends when the client closes the socket or the server disposes it.
    /// </summary>
    private async Task RunConnectionAsync(Connection connection)
    {
        var chunk = new byte[64 * 1024];
        using var pending = new MemoryStream();
        var opened = false;
        try
        {
            while (true)
            {
                var count = await connection.Socket.ReceiveAsync(chunk, SocketFlags.None).ConfigureAwait(false);
                if (count == 0) return;
                var start = 0;
                int newline;
                while ((newline = Array.IndexOf(chunk, (byte)'\n', start, count - start)) >= 0)
                {
                    pending.Write(chunk, start, newline - start);
                    start = newline + 1;
                    var length = (int)pending.Length;
                    var message = Decode(pending.GetBuffer().AsSpan(0, length));
                    pending.SetLength(0);
                    Probe("message", ("kind", KindOf(message)));
                    if (opened)
                    {
                        if (message is ComposerMessage.Written) MarkDelivered(connection);
                        else if (message is ComposerMessage.Catalog catalog) RaiseCatalog(connection, catalog);
                        continue;
                    }
                    if (!await OpenAsync(connection, message, length).ConfigureAwait(false)) return;
                    opened = true;
                }
                pending.Write(chunk, start, count - start);
                if (pending.Length <= ComposerMessage.MaxLineBytes) continue;
                pending.SetLength(0);
                if (opened) continue;
                log("composer: request line exceeds the size cap");
                Probe("message", ("kind", "oversize"));
                await SendAsync(connection, new ComposerMessage.Error("Request is too large."), closeAfter: true).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away, or Stop / a closing reply disposed the socket.
        }
        catch (Exception e)
        {
            log($"composer: connection failed, {e.GetType().Name}");
        }
        finally
        {
            Finish(connection);
        }
    }

    private static ComposerMessage? Decode(ReadOnlySpan<byte> line)
    {
        try
        {
            return ComposerMessage.DecodeLine(line);
        }
        catch (ComposerProtocolException)
        {
            return null;
        }
    }

    /// <summary>Handles the first line. Returns false when the connection was answered and closed.</summary>
    private async Task<bool> OpenAsync(Connection connection, ComposerMessage? message, int length)
    {
        if (message is not ComposerMessage.Open open)
        {
            log($"composer: invalid request ({length} bytes)");
            await SendAsync(connection, new ComposerMessage.Error("Invalid request."), closeAfter: true).ConfigureAwait(false);
            return false;
        }
        lock (_gate)
        {
            // Stop may have ended this connection meanwhile.
            if (!_connections.Contains(connection)) return false;
            if (_active is null)
            {
                _active = connection;
                var session = new ComposerSession(connection.Id);
                log($"composer: session {connection.Id} opened ({length} bytes)");
                Post(() => SessionOpened?.Invoke(session, open.Text, open.FileName));
                return true;
            }
            log("composer: rejected a second session as busy");
            Post(() => BusyRejected?.Invoke());
        }
        Probe("message", ("kind", "busy"));
        await SendAsync(connection, new ComposerMessage.Busy(), closeAfter: true).ConfigureAwait(false);
        return false;
    }

    private void MarkDelivered(Connection connection)
    {
        lock (_gate)
        {
            if (connection.AwaitsWritten) connection.Delivered = true;
        }
    }

    /// <summary>Raises <see cref="CatalogReceived"/> for the active session's first catalog before its reply; else ignores it.</summary>
    private void RaiseCatalog(Connection connection, ComposerMessage.Catalog catalog)
    {
        lock (_gate)
        {
            if (_active != connection || connection.Replied || connection.CatalogRaised) return;
            connection.CatalogRaised = true;
            var session = new ComposerSession(connection.Id);
            Post(() => CatalogReceived?.Invoke(session, catalog.Agent, catalog.Items));
        }
    }

    /// <summary>
    /// Writes one line; closes the connection afterwards when asked, or when the line cannot be encoded or written
    /// within <see cref="WriteTimeout"/>. Closing disposes the socket: the line already queued is still read by the
    /// client, which then sees the end.
    /// </summary>
    private async Task SendAsync(Connection connection, ComposerMessage message, bool closeAfter)
    {
        byte[] line;
        try
        {
            line = ComposerMessage.EncodeLine(message);
        }
        catch (ComposerProtocolException)
        {
            log("composer: reply could not be encoded");
            line = ComposerMessage.EncodeLine(new ComposerMessage.Error("Text is too large."));
            closeAfter = true;
        }
        Probe("message", ("kind", "reply-" + KindOf(message)));
        try
        {
            using var timeout = new CancellationTokenSource(WriteTimeout);
            var sent = 0;
            while (sent < line.Length)
                sent += await connection.Socket.SendAsync(line.AsMemory(sent), SocketFlags.None, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            log($"composer: reply write failed ({line.Length} bytes)");
            closeAfter = true;
        }
        if (closeAfter) Finish(connection);
    }

    /// <summary>Closes a connection and ends its session, if it had one. Idempotent.</summary>
    private void Finish(Connection connection)
    {
        bool ended;
        lock (_gate) ended = EndLocked(connection);
        if (ended) connection.Socket.Dispose();
    }

    /// <summary>Unregisters a connection and reports the end of its session. False if it was already ended.</summary>
    private bool EndLocked(Connection connection)
    {
        if (!_connections.Remove(connection)) return false;
        if (_active == connection)
        {
            _active = null;
            var session = new ComposerSession(connection.Id);
            var delivered = connection.Delivered;
            log($"composer: session {connection.Id} ended (delivered {delivered})");
            Post(() => SessionEnded?.Invoke(session, delivered));
        }
        return true;
    }

    /// <summary>Raises an event on the UI thread. Called under the lock, so events keep the order of the changes.</summary>
    private void Post(Action raise) => dispatcher.TryEnqueue(() => raise());

    /// <summary>The message's type as a lowercase word ("open", "catalog", ...); "invalid" for a line that did not decode. Never the text.</summary>
    private static string KindOf(ComposerMessage? message) => message?.GetType().Name.ToLowerInvariant() ?? "invalid";

    /// <summary>One line to composer.jsonl (DEBUG builds only): states and kinds, never prompt text.</summary>
    [Conditional("DEBUG")]
    private static void Probe(string name, (string Key, object Value) field)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("composer", new Dictionary<string, object?> { ["event"] = name, [field.Key] = field.Value });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"PopGuy: composer: probe log write failed ({e.GetType().Name})");
        }
    }
}
