using System.Reflection;
using Microsoft.UI.Dispatching;
using PopGuy.Core.Settings;
using PopGuy.Linux.Core.Update;
using PopGuy.Platform.SystemServices;

namespace PopGuy.Services;

/// <summary>Where an update check stands.</summary>
internal enum UpdateState { Idle, Checking, Downloading, Ready, UpToDate, Failed }

/// <summary>
/// Linux twin of windows/src/PopGuy.App/Services/UpdateService.cs (Velopack: Windows-only), same public API and cadence:
/// with <see cref="AppSettings.AutomaticallyChecksForUpdates"/> on it checks 10 s after launch and once a day. A trusted
/// AppImage downloads a found update in the background (<see cref="AppImageUpdater"/>: size and sha256 checked, then
/// renamed over the AppImage) and waits in <see cref="UpdateState.Ready"/>; <see cref="ApplyAndRestart"/> starts the new
/// file and asks the app to quit. A .deb only reads the feed: a newer version is a line of text (apt, or the download
/// page), never <see cref="UpdateState.Ready"/>, so there is no Update now button. A publish folder has no update path
/// (<see cref="IsInstalled"/> false). The work runs on the thread pool; the state and <see cref="Changed"/> are on the UI thread.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly SettingsStore _settings;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly AppImageUpdater? _updater;
    private readonly InstallKind _kind;
    private readonly DispatcherQueueTimer _timer;
    private readonly CancellationTokenSource _cancel = new();
    private string? _manualNotice;
    private bool _disposed;

    public UpdateService(SettingsStore settings, DispatcherQueue dispatcher, Action<string> log)
    {
        _settings = settings;
        _dispatcher = dispatcher;
        _log = log;
        try
        {
            if (OperatingSystem.IsLinux() && AppImageUpdater.Kind is var kind and not InstallKind.None)
            {
                _updater = AppImageUpdater.Create(RunningVersion(), AppImageUpdater.RunningAppImage);
                _kind = kind;
            }
        }
        catch (Exception e)
        {
            // An unreadable environment: no updates, never a failed launch.
            _log($"updates: not available, {e.GetType().Name}");
        }
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (t, _) =>
        {
            t.Stop();
            _ = CheckAsync(userInitiated: false);
        };
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>The state, the pending version or the last result changed. UI thread.</summary>
    public event Action? Changed;

    /// <summary>Update now: PopGuy is to quit, so the new file can take over (it is already started). UI thread.</summary>
    public event Action? ExitRequested;

    /// <summary>An update path exists: a trusted AppImage (replaced in place) or the .deb (apt, or a download).</summary>
    public bool IsInstalled => _updater is not null;

    public UpdateState State { get; private set; }

    /// <summary>The downloaded version, sanitized for display; null until one is ready.</summary>
    public string? PendingVersion { get; private set; }

    /// <summary>
    /// Whether Check for Updates may start a check now (an update path, no check or download running, no update waiting:
    /// then Update now is the offer).
    /// </summary>
    public bool CanCheck =>
        IsInstalled && State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready);

    /// <summary>The About card's line for the current state, or null when there is nothing to say yet.</summary>
    public string? StatusText => State switch
    {
        _ when !IsInstalled => "Updates come with the installed version of PopGuy.",
        UpdateState.Checking => "Checking for updates…",
        UpdateState.Downloading => "Downloading the update…",
        UpdateState.Ready => $"Update available — v{PendingVersion}",
        _ when _manualNotice is not null => _manualNotice,
        UpdateState.UpToDate => "You're on the latest version.",
        UpdateState.Failed => "Could not check for updates. Check your internet connection and try again.",
        _ => null,
    };

    /// <summary>Starts the automatic checks when they are on. UI thread.</summary>
    public void Start() => Schedule(FirstCheckDelay);

    /// <summary>Check for Updates (footer, About, tray): a check now, whatever the automatic setting. UI thread.</summary>
    public void CheckNow()
    {
        if (CanCheck) _ = CheckAsync(userInitiated: true);
    }

    /// <summary>
    /// Update now: starts the new AppImage with <c>--wait-pid</c> (it waits for this process to exit before it claims the
    /// single-instance name), then <see cref="ExitRequested"/> shuts PopGuy down (history saved, hooks removed). UI thread.
    /// </summary>
    public void ApplyAndRestart()
    {
        if (_kind != InstallKind.AppImage || State != UpdateState.Ready) return;
        var appImage = AppImageUpdater.RunningAppImage;
        if (appImage is null || !AppImageUpdater.Relaunch(appImage, PendingVersion))
        {
            _log("updates: not applied, the new version could not be started");
            SetState(UpdateState.Failed);
            return;
        }
        _log($"updates: applying {PendingVersion}");
        ExitRequested?.Invoke();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _cancel.Cancel();
        _settings.Changed -= OnSettingsChanged;
    }

    /// <summary>
    /// Checks the feed, then downloads a newer version (an AppImage). A failure is logged with its type only (never a URL)
    /// and shown as <see cref="UpdateState.Failed"/>; an automatic check that fails says nothing until the user looks.
    /// </summary>
    private async Task CheckAsync(bool userInitiated)
    {
        if (_updater is not { } updater || !CanCheck) return;
        _manualNotice = null;
        if (userInitiated) updater.ForgetFailure();
        SetState(UpdateState.Checking);
        try
        {
            var result = await Task.Run(() => updater.CheckAsync(_cancel.Token));
            if (_disposed) return;
            switch (result)
            {
                case UpdateFeedOffer offer:
                    await HandleOfferAsync(updater, offer);
                    break;
                case UpdateFeedRejected rejected:
                    _log($"updates: feed refused, {rejected.Error}");
                    SetState(UpdateState.Failed);
                    break;
                default:
                    _log("updates: up to date");
                    SetState(UpdateState.UpToDate);
                    break;
            }
        }
        catch (Exception e)
        {
            _log($"updates: check failed{(userInitiated ? "" : " (automatic)")}, {e.GetType().Name}");
            if (!_disposed) SetState(UpdateState.Failed);
        }
        finally
        {
            if (!_disposed && State != UpdateState.Ready) Schedule(CheckInterval);
        }
    }

    /// <summary>A .deb, or an AppImage whose folder takes no file, shows the notice; an AppImage downloads and is ready.</summary>
    private async Task HandleOfferAsync(AppImageUpdater updater, UpdateFeedOffer offer)
    {
        var version = SanitizedVersion(offer.Version.ToString());
        if (version is null)
        {
            SetState(UpdateState.Failed);
            return;
        }
        if (_kind == InstallKind.Deb)
        {
            var aptEnabled = await Task.Run(() => AptSource.IsEnabledAt(AptSource.SourcesPath));
            if (_disposed) return;
            _log($"updates: {version} is available (.deb)");
            _manualNotice = UpdateInstall.DebNotice(version, aptEnabled);
            SetState(UpdateState.UpToDate);
            return;
        }
        SetState(UpdateState.Downloading);
        var installed = await Task.Run(() => updater.InstallAsync(offer, _ => { }, _cancel.Token));
        if (_disposed) return;
        switch (installed)
        {
            case AppImageInstallResult.Installed:
                PendingVersion = version;
                _log($"updates: {PendingVersion} ready");
                SetState(UpdateState.Ready);
                break;
            case AppImageInstallResult.FolderNotWritable:
                _log($"updates: {version} could not replace the AppImage");
                _manualNotice = UpdateInstall.DebNotice(version, aptEnabled: false);
                SetState(UpdateState.UpToDate);
                break;
            default:
                _log($"updates: {version} failed its integrity check");
                SetState(UpdateState.Failed);
                break;
        }
    }

    private void SetState(UpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }

    /// <summary>The next automatic check after <paramref name="delay"/>, while they are on and nothing is ready.</summary>
    private void Schedule(TimeSpan delay)
    {
        _timer.Stop();
        if (!IsInstalled || !_settings.Current.AutomaticallyChecksForUpdates || State == UpdateState.Ready) return;
        _timer.Interval = delay;
        _timer.Start();
    }

    /// <summary>Queued: a change may be saved from any thread. Turning the automatic checks on schedules the next one.</summary>
    private void OnSettingsChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        if (!_settings.Current.AutomaticallyChecksForUpdates) _timer.Stop();
        else if (!_timer.IsRunning && CanCheck) Schedule(FirstCheckDelay);
    });

    /// <summary>The running version: the assembly's informational version without its +commit suffix; 0.0.0 when unreadable.</summary>
    private static Version RunningVersion()
    {
        var text = typeof(UpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion?.Split('+')[0];
        return Version.TryParse(text, out var version) ? version : new Version(0, 0, 0);
    }

    /// <summary>
    /// Only ASCII letters, digits, '.', '-', '+' and spaces, trimmed, at most 32 characters; empty is null. The version
    /// comes from the feed, so nothing else reaches the UI.
    /// </summary>
    internal static string? SanitizedVersion(string raw)
    {
        var kept = new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or ' ').ToArray()).Trim();
        if (kept.Length > 32) kept = kept[..32].Trim();
        return kept.Length == 0 ? null : kept;
    }
}
