using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Linux.Core.SystemServices;
using PopGuy.Linux.Core.Update;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>What <see cref="AppImageUpdater.InstallAsync"/> ended with; a download that stopped throws instead.</summary>
public enum AppImageInstallResult
{
    /// <summary>The new version is the AppImage file now; the next start runs it.</summary>
    Installed,

    /// <summary>The AppImage's folder takes no new file, or the file could not be replaced.</summary>
    FolderNotWritable,

    /// <summary>The download is not the file the feed names.</summary>
    Corrupt,
}

/// <summary>
/// The Linux side of the app's updater: reads the update feed (<see cref="UpdateFeed"/> verifies it) and, for an AppImage,
/// puts a verified download in the place of the file the app runs from; that version runs after a restart. A .deb only
/// reads the feed. Requests send no header of their own (nothing about the user or the machine), do not follow redirects
/// by themselves (this class follows them, to https only), and stop on a timeout, which throws as any other failure does.
/// <para>Not thread-safe: the service runs one check, and one install after it, at a time.</para>
/// </summary>
/// <param name="http">A client without automatic redirects and without a timeout.</param>
/// <param name="feedUrl">The feed; its signature is at the same URL plus <c>.sig</c>.</param>
/// <param name="publicKey"><see cref="UpdateFeed.Verify"/>'s; null for the release key.</param>
/// <param name="assetBase"><see cref="UpdateFeed.Verify"/>'s.</param>
/// <param name="running">The running version.</param>
/// <param name="appImage">The file to replace (<see cref="RunningAppImage"/>); null for a .deb.</param>
/// <param name="allowInsecure">A DEBUG test server over plain http: its redirects may stay on http.</param>
[UnsupportedOSPlatform("windows")]
public sealed class AppImageUpdater(
    HttpClient http, string feedUrl, string? publicKey, string assetBase, Version running, string? appImage,
    bool allowInsecure = false)
{
    /// <summary>The feed and its signature, together.</summary>
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A download with no new byte for this long (the response headers included) has stopped.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);

    private const int MaxRedirects = 10;
    private const int BufferSize = 128 * 1024;

    /// <summary>A new AppImage keeps the old one's permissions, never its setuid, setgid or sticky bit.</summary>
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    /// <summary>EROFS, an <see cref="IOException"/>'s HResult when the file system is read-only.</summary>
    private const int ReadOnlyFileSystem = 30;

    /// <summary>COR_E_IO: opening a file fails with it only when its preallocation found the disk full.</summary>
    private const int PreallocationFailed = unchecked((int)0x80131620);

    /// <summary>A download that would fail the same way again, and how it failed.</summary>
    private sealed record Failure(string Sha256, AppImageInstallResult Result);

    private volatile Failure? _failure;

    /// <summary>The version <see cref="InstallAsync"/> put in place of the running one; null when none was.</summary>
    public Version? InstalledVersion { get; private set; }

    /// <summary>The updater of this process, on the production feed (a DEBUG build: or a test server's, from the
    /// environment; a release build has no override).</summary>
    public static AppImageUpdater Create(Version running, string? appImage)
    {
        var (feedUrl, publicKey, assetBase) = (UpdateInstall.ProductionFeedUrl, (string?)null, UpdateFeed.ProductionAssetBase);
        var insecure = false;
#if DEBUG
        feedUrl = UpdateInstall.FeedUrl(Environment.GetEnvironmentVariable("POPGUY_UPDATE_FEED_URL"));
        publicKey = Environment.GetEnvironmentVariable("POPGUY_UPDATE_TEST_PUBKEY") ?? publicKey;
        assetBase = Environment.GetEnvironmentVariable("POPGUY_UPDATE_ASSET_BASE") ?? assetBase;
        insecure = feedUrl.StartsWith("http://", StringComparison.Ordinal)
            || assetBase.StartsWith("http://", StringComparison.Ordinal);
#endif
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new AppImageUpdater(http, feedUrl, publicKey, assetBase, running, appImage, insecure);
    }

    /// <summary>The AppImage file this process runs from, or null (a .deb, a publish folder, or an untrusted
    /// <c>$APPIMAGE</c>: <see cref="AppImageTrust"/> decides).</summary>
    public static string? RunningAppImage
    {
        get
        {
            var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
            return AppImageTrust.IsTrusted(appImage, Environment.GetEnvironmentVariable("APPDIR"), Environment.ProcessPath)
                ? appImage
                : null;
        }
    }

    /// <summary>How this process was installed (see <see cref="UpdateInstall.Classify"/>).</summary>
    public static InstallKind Kind =>
        UpdateInstall.Classify(RunningAppImage is not null, AppContext.BaseDirectory);

    /// <summary>Reads the feed; first deletes what a crash during a download left behind.</summary>
    public async Task<UpdateFeedResult> CheckAsync(CancellationToken cancellationToken)
    {
        DeleteLeftovers();
        Probe("check", null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FeedTimeout);
        try
        {
            var feed = await ReadFeedFileAsync(feedUrl, timeout.Token).ConfigureAwait(false);
            var signature = await ReadFeedFileAsync(feedUrl + UpdateInstall.SignatureSuffix, timeout.Token).ConfigureAwait(false);
            return UpdateFeed.Verify(feed, signature.Span, running, UpdateFeed.CurrentArchitecture, publicKey, assetBase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The update server did not answer in time.");
        }
    }

    /// <summary>
    /// Downloads <paramref name="offer"/> into a hidden 0600 file next to the AppImage, checks its size and sha256, makes it
    /// executable and renames it over the AppImage. Whatever else happens, the AppImage stays as it was and the hidden file
    /// is deleted. A version already in place is not downloaded again, nor one that failed its verification or could not
    /// replace the file (until <see cref="ForgetFailure"/>): those answer at once. The file's space is reserved first
    /// (where the file system can), so a full disk throws before any request.
    /// </summary>
    /// <param name="progress">The percent downloaded, at each change.</param>
    public async Task<AppImageInstallResult> InstallAsync(
        UpdateFeedOffer offer, Action<int> progress, CancellationToken cancellationToken)
    {
        if (appImage is null) throw new InvalidOperationException("There is no AppImage to replace.");
        if (offer.Version <= InstalledVersion) return AppImageInstallResult.Installed;
        if (_failure is { } failure && failure.Sha256 == offer.Sha256) return failure.Result;
        var mode = File.GetUnixFileMode(appImage); // Throws when the AppImage is gone, before anything is downloaded.
        var partial = Path.Combine(Path.GetDirectoryName(appImage)!, UpdateInstall.NewPartialName());
        FileStream file;
        try
        {
            file = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                PreallocationSize = offer.Size, // Not the file's length: that is still what was written.
            });
        }
        catch (IOException e) when (e.HResult == PreallocationFailed)
        {
            throw new IOException("There is not enough free disk space.", e);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == ReadOnlyFileSystem)
        {
            Log($"no new file next to the AppImage: {e.GetType().Name}");
            return AppImageInstallResult.FolderNotWritable;
        }
        try
        {
            await using (file.ConfigureAwait(false))
            {
                Probe("download", offer.Version);
                var check = await DownloadAsync(offer, file, progress, cancellationToken).ConfigureAwait(false);
                if (check != UpdateDownloadCheck.Ok)
                {
                    Log($"the download of {offer.Version} was refused: {check}");
                    return check == UpdateDownloadCheck.WrongHash
                        ? Failed(AppImageInstallResult.Corrupt)
                        : AppImageInstallResult.Corrupt;
                }
                Probe("verified", offer.Version);
                File.SetUnixFileMode(file.SafeFileHandle, mode & Permissions | UnixFileMode.UserExecute);
                file.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(partial, appImage, overwrite: true); // rename(2)
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log($"could not replace the AppImage: {e.GetType().Name}");
                return Failed(AppImageInstallResult.FolderNotWritable);
            }
            InstalledVersion = offer.Version;
            Probe("replaced", offer.Version);
            Log($"{offer.Version} is in place");
            return AppImageInstallResult.Installed;
        }
        finally
        {
            TryDelete(partial); // Already gone once renamed.
        }

        AppImageInstallResult Failed(AppImageInstallResult result)
        {
            _failure = new Failure(offer.Sha256, result);
            return result;
        }
    }

    /// <summary>The next <see cref="InstallAsync"/> downloads again what failed (the user asked for it).</summary>
    public void ForgetFailure() => _failure = null;

    /// <summary>
    /// Starts <paramref name="executable"/> (the AppImage file, else this binary) with <c>--wait-pid &lt;this pid&gt;</c>: the
    /// new process waits for this one to exit before it claims the single-instance name. Files this process inherited are
    /// marked close-on-exec first (the AppImage runtime hands the app the write end of its keep-alive pipe; leaking it
    /// keeps the old mount and the replaced file until the new process quits). Returns false when the start failed.
    /// </summary>
    public static bool Relaunch(string executable, string? version)
    {
        try
        {
            KeepInheritedFilesFromRelaunch();
            var info = new ProcessStartInfo(executable) { UseShellExecute = false };
            info.ArgumentList.Add(UpdateInstall.WaitPidArgument);
            info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            using var process = Process.Start(info);
            if (process is null) return false;
            Probe("relaunched", version);
            Log("relaunched");
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"could not relaunch: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>Marks every file this process inherited (above stderr) close-on-exec. .NET opens its own files so already.
    /// Best effort: a file it cannot mark stays inherited.</summary>
    private static void KeepInheritedFilesFromRelaunch()
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd").ToArray())
            {
                if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var fd)
                    || fd <= 2) continue;
                var flags = fcntl(fd, GetFdFlags, 0);
                if (flags >= 0 && (flags & CloseOnExec) == 0) fcntl(fd, SetFdFlags, flags | CloseOnExec);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not mark inherited files: {e.GetType().Name}");
        }
    }

    private const int GetFdFlags = 1; // F_GETFD
    private const int SetFdFlags = 2; // F_SETFD
    private const int CloseOnExec = 1; // FD_CLOEXEC

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int command, int argument);

    /// <summary>Writes the offer's file to <paramref name="file"/>, at most its size, and checks what was written.</summary>
    private async Task<UpdateDownloadCheck> DownloadAsync(
        UpdateFeedOffer offer, FileStream file, Action<int> progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await GetAsync(offer.AssetUrl, stall.Token).ConfigureAwait(false);
            using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var (written, percent) = (0L, -1);
            int read;
            while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                written += read;
                if (written > offer.Size) return UpdateDownloadCheck.WrongSize;
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                var now = (int)(written * 100 / offer.Size);
                if (now != percent) progress(percent = now);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The server stopped sending.");
        }
        file.Position = 0;
        return await UpdateFeed.CheckDownloadAsync(file, offer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The feed or its signature; one byte more than allowed is enough for <see cref="UpdateFeed.Verify"/> to refuse it.</summary>
    private async Task<ReadOnlyMemory<byte>> ReadFeedFileAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = new byte[UpdateFeed.MaxFeedBytes + 1];
        var length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        return bytes.AsMemory(0, length);
    }

    /// <summary>
    /// A GET that follows redirects itself (GitHub sends a release download to its CDN host; the feed's signature and the
    /// asset's sha256 make the host irrelevant to trust), only to https (a DEBUG test server over http keeps http).
    /// Any answer but a success throws, with its status only.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            if (url.Scheme != "https" && !(allowInsecure && url.Scheme == "http"))
                throw new HttpRequestException("The update server is not reached over https.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
                if (!redirect || hop == MaxRedirects || response.Headers.Location is not { } location)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                url = new Uri(url, location);
            }
        }
    }

    private void DeleteLeftovers()
    {
        if (appImage is null) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(appImage)!))
                if (UpdateInstall.IsPartialName(Path.GetFileName(path)))
                    TryDelete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not look for unfinished downloads: {e.GetType().Name}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"could not delete an unfinished download: {e.GetType().Name}");
        }
    }

    private static void Log(string message) => global::System.Diagnostics.Debug.WriteLine($"PopGuy: update: {message}");

    /// <summary>DEBUG-only update.jsonl line: the event and the version, never a URL or a path.</summary>
    [Conditional("DEBUG")]
    private static void Probe(string name, object? version)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("update", new Dictionary<string, object?>
            {
                ["event"] = name, ["version"] = version?.ToString(),
            });
        }
        catch (Exception)
        {
            // A probe never breaks the update.
        }
    }
}
