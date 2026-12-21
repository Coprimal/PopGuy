using Tmds.DBus.Protocol;

namespace PopGuy.Platform.Interop;

/// <summary>
/// The app's D-Bus connections (Tmds.DBus.Protocol, the EchoDiar shape): one session and one system connection, each
/// made on first use and reused, and our own <c>new DBusConnection(address)</c> rather than the auto-connect
/// <c>DBusConnection.Session</c>. A failed connect is not kept. Every public member returns a failure value instead of
/// throwing, and waits at most the time it is given. Thread-safe; nothing captures the caller's synchronization context.
/// </summary>
internal static class DBus
{
    /// <summary>Writes a message. <see cref="MessageWriter"/> is a ref struct: a helper given it by value writes into a
    /// copy, and the call never goes out.</summary>
    public delegate void MessageBody(ref MessageWriter writer);

    /// <summary>How long a connect may take.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly Lock s_lock = new();
    private static Task<DBusConnection?>? s_session;
    private static Task<DBusConnection?>? s_system;

    /// <summary>The shared session connection; null when there is no session bus or it did not answer in time.</summary>
    public static Task<DBusConnection?> SessionAsync()
    {
        lock (s_lock)
        {
            if (s_session is null || (s_session.IsCompleted && s_session.Result is null))
                s_session = Task.Run(() => TryConnectAsync(DBusAddress.Session));
            return s_session;
        }
    }

    /// <summary>The shared system connection; null when there is no system bus or it did not answer in time.</summary>
    public static Task<DBusConnection?> SystemAsync()
    {
        lock (s_lock)
        {
            if (s_system is null || (s_system.IsCompleted && s_system.Result is null))
                s_system = Task.Run(() => TryConnectAsync(DBusAddress.System));
            return s_system;
        }
    }

    /// <summary>A new connection (never shared, the caller disposes it) to <paramref name="address"/>; null on failure.</summary>
    public static Task<DBusConnection?> ConnectAsync(string address) => TryConnectAsync(address);

    /// <summary>A message built by <paramref name="body"/> on <paramref name="connection"/>.</summary>
    public static MessageBuffer Build(DBusConnection connection, MessageBody body)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            body(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// A method call and its reply read by <paramref name="reader"/>, waiting at most <paramref name="timeout"/> (and
    /// until <paramref name="ct"/> is cancelled). <see cref="CallOutcome"/> says why there is no value; never throws.
    /// </summary>
    public static async Task<CallResult<T>> CallAsync<T>(
        DBusConnection connection, MessageBody body, MessageValueReader<T> reader, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var value = await connection.CallMethodAsync(Build(connection, body), reader, null)
                .WaitAsync(timeout, ct).ConfigureAwait(false);
            return new(CallOutcome.Ok, value);
        }
        catch (TimeoutException)
        {
            return new(CallOutcome.TimedOut, default);
        }
        catch (OperationCanceledException)
        {
            return new(CallOutcome.TimedOut, default);
        }
        catch (DBusErrorReplyException)
        {
            // The peer answered with an error (unknown name, unknown method, defunct object).
            return new(CallOutcome.Error, default);
        }
        catch (Exception)
        {
            return new(CallOutcome.Failed, default);
        }
    }

    private static async Task<DBusConnection?> TryConnectAsync(string? address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        DBusConnection? connection = null;
        try
        {
            connection = new DBusConnection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(ConnectTimeout).ConfigureAwait(false);
            return connection;
        }
        catch (Exception)
        {
            connection?.Dispose();
            return null;
        }
    }
}

/// <summary>Why a D-Bus call has, or has not, a value.</summary>
internal enum CallOutcome
{
    Ok,

    /// <summary>The peer answered with a D-Bus error: the object or interface is not there.</summary>
    Error,

    /// <summary>No answer in time (a hung peer), or the call was cancelled.</summary>
    TimedOut,

    /// <summary>The connection or the reply failed.</summary>
    Failed,
}

internal readonly record struct CallResult<T>(CallOutcome Outcome, T? Value)
{
    public bool Ok => Outcome == CallOutcome.Ok;
}
