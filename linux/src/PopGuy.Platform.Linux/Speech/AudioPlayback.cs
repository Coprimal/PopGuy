using System.Diagnostics;
using PopGuy.Core.Speak;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Speech;

/// <summary>
/// The one audio player for system and cloud speech, on a GStreamer <c>playbin</c> (spike 2.5). The audio goes to a
/// temp file (mode 0600) in a 0700 folder under the runtime dir, played through a file uri and deleted afterwards. A
/// new play stops the current one, whose task then throws OperationCanceledException, as does a cancel. A missing
/// GStreamer or playbin, or a failed pipeline, throws InvalidOperationException (the Windows failure type): the caller
/// treats it as nothing to play. The pipeline runs on a pool thread; <c>started</c> is called on it. Neither the audio
/// nor the file path is ever logged.
/// </summary>
public sealed class AudioPlayback : IAudioPlayback
{
    private const int PollMs = 10;
    private readonly object _gate = new();
    private Session? _current;

    public async Task PlayAsync(Stream audio, string contentType, Action started, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(started);
        var session = new Session();
        try
        {
            ct.ThrowIfCancellationRequested();
            Session? previous;
            lock (_gate)
            {
                previous = _current;
                _current = session;
            }
            previous?.Stop();

            using (ct.Register(static s => ((Session)s!).Stop(), session))
                await Task.Run(() => session.Run(audio, contentType, started, ct), CancellationToken.None);
        }
        finally
        {
            lock (_gate)
            {
                if (_current == session)
                    _current = null;
            }
            await audio.DisposeAsync();
        }
    }

    private sealed class Session
    {
        private readonly object _gate = new();
        private nint _pipeline;
        private bool _stopped;

        /// <summary>Stops at once from any thread: the pipeline goes to NULL and the running loop then throws cancelled.</summary>
        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                if (_pipeline != 0)
                    GStreamer.SetState(_pipeline, GStreamer.StateNull);
            }
        }

        public void Run(Stream audio, string contentType, Action started, CancellationToken ct)
        {
            var begin = Stopwatch.GetTimestamp();
            string? path = null;
            nint bus = 0;
            try
            {
                if (!GStreamer.TryInit())
                    throw new InvalidOperationException("The audio could not be played (GStreamer is not available).");
                ThrowIfStopped(ct);
                path = WriteTempFile(audio, contentType);
                ThrowIfStopped(ct);

                var pipeline = GStreamer.MakeElement("playbin");
                if (pipeline == 0)
                    throw new InvalidOperationException("The audio could not be played (no playbin).");
                lock (_gate)
                    _pipeline = pipeline;
                if (!GStreamer.SetUri(pipeline, new Uri(path).AbsoluteUri))
                    throw new InvalidOperationException("The audio could not be played (bad uri).");
                bus = GStreamer.GetBus(pipeline);

                lock (_gate)
                {
                    if (_stopped)
                        throw new OperationCanceledException();
                    if (GStreamer.SetState(pipeline, GStreamer.StatePlaying) == GStreamer.StateChangeFailure)
                        throw new InvalidOperationException("The audio could not be played (pipeline start failed).");
                }

                var hasStarted = false;
                while (true)
                {
                    ThrowIfStopped(ct);
                    if (!hasStarted && IsPlaying(pipeline))
                    {
                        hasStarted = true;
                        Probe(begin);
                        started();
                    }
                    if (TryPop(bus, 0, GStreamer.MessageError))
                        throw new InvalidOperationException("The audio could not be played (pipeline error).");
                    if (TryPop(bus, PollMs * 1_000_000UL, GStreamer.MessageEos))
                    {
                        // A clip too short to report Playing was still heard: started comes first.
                        if (!hasStarted)
                        {
                            Probe(begin);
                            started();
                        }
                        return;
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (_pipeline != 0)
                    {
                        GStreamer.SetState(_pipeline, GStreamer.StateNull);
                        if (bus != 0)
                            GStreamer.ObjectUnref(bus);
                        GStreamer.ObjectUnref(_pipeline);
                        _pipeline = 0;
                    }
                }
                if (path != null)
                    TryDelete(path);
            }
        }

        private void ThrowIfStopped(CancellationToken ct)
        {
            bool stopped;
            lock (_gate)
                stopped = _stopped;
            if (stopped || ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
        }

        private bool IsPlaying(nint pipeline)
        {
            lock (_gate)
            {
                if (_stopped)
                    return false;
                return GStreamer.GetState(pipeline, out var state, out _, 0) == GStreamer.StateChangeSuccess
                    && state == GStreamer.StatePlaying;
            }
        }

        private static bool TryPop(nint bus, ulong timeoutNs, uint types)
        {
            var msg = GStreamer.BusTimedPopFiltered(bus, timeoutNs, types);
            if (msg == 0)
                return false;
            GStreamer.MiniObjectUnref(msg);
            return true;
        }

        private static void Probe(long begin)
        {
#if DEBUG
            var ms = (long)Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (OperatingSystem.IsLinux())
                ProbeLog.Write("media", new Dictionary<string, object?> { ["event"] = "playback", ["playbackStartMs"] = ms });
#endif
        }

        private static string WriteTempFile(Stream audio, string contentType)
        {
            var dir = EnsureDir();
            var ext = contentType.Split(';')[0].Trim().ToLowerInvariant() switch
            {
                "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
                "audio/mpeg" or "audio/mp3" => ".mp3",
                "audio/ogg" => ".ogg",
                _ => ".bin",
            };
            var path = Path.Combine(dir, Path.GetRandomFileName() + ext);
            try
            {
                using var file = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                audio.CopyTo(file);
            }
            catch
            {
                TryDelete(path);
                throw;
            }
            return path;
        }

        private static string EnsureDir()
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            string root = !string.IsNullOrEmpty(runtime) && Path.IsPathRooted(runtime) && Directory.Exists(runtime)
                ? runtime
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
            var dir = Path.Combine(root, "popguy");
            Directory.CreateDirectory(dir, mode);
            File.SetUnixFileMode(dir, mode);
            return dir;
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception) { /* a temp file left behind is cleaned with the runtime dir */ }
        }
    }
}
