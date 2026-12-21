using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using PopGuy.Core.Diagnostics;
using PopGuy.Onboarding;
using PopGuy.Services;
using PopGuy.Settings;
#if DEBUG
using System.Runtime.InteropServices;
using System.Text.Json;
#endif

namespace PopGuy;

public partial class App : Application
{
    /// <summary>Settings and history root, the real %APPDATA%\PopGuy (unpackaged: no file system virtualization).</summary>
    internal static string DataRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PopGuy");

    /// <summary>The assembly informational version (the csproj Version, or CI's 0.0.run number, plus any +commit suffix).</summary>
    internal static string Version { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The app icon, copied next to PopGuy.exe: the tray icon and the windows' title bar icon.</summary>
    internal static string IconPath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "PopGuy.ico");

    private SettingsWindow? _settingsWindow;
    private OnboardingWindow? _onboardingWindow;
    private AppServices? _services;
    private TrayIcon? _tray;
    private DispatcherQueue? _dispatcher;
    private bool _shutDown;

    /// <summary>The most stack frames a crash line writes, one log line each (a log line is cut at 2,000 characters).</summary>
    private const int MaxStackFrames = 40;

    public App()
    {
        InitializeComponent();
        // A tray app: closing Settings (the last window) must not end it; only Exit does (Quit PopGuy).
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
#if DEBUG
        WriteLaunchProbe();
        // DEBUG harnesses (--spike, --probe-uia, --import-key, --seed-settings): no tray icon, exit when done.
        if (PopGuy.Debug.Probes.TryStart(Exit)) return;
        // --selftest-toolbar: Paste back goes to the app that was in front at launch.
        var selfTestSource = PopGuy.Debug.Probes.SelfTestToolbarRequested
            ? PopGuy.Platform.SystemServices.ForegroundApp.Snapshot()
            : null;
#endif
        // PopGuy starts in the tray only: no window until Settings opens, except the wizard on a first launch.
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        try
        {
            _services = AppServices.Start(_dispatcher);
            UnhandledException += OnUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnFatalException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            _services.SettingsRequested += ShowSettings;
            _services.SetupGuideRequested += ShowOnboarding;
            _services.EmojiSettingsRequested += ShowEmojiPickerSettings;
            _services.Updates.ExitRequested += Shutdown;
#if DEBUG
            if (selfTestSource is not null) _services.ShowCannedToolbar(PopGuy.Debug.Probes.SelfTestText, selfTestSource);
#endif
        }
        catch (Exception e)
        {
            // A failed AppServices.Start logged itself. Without the triggers, and with no tray icon or window to quit
            // from, PopGuy exits rather than linger unseen (a later launch would only be redirected to it).
            System.Diagnostics.Debug.WriteLine($"PopGuy services did not start: {e.GetType().Name}");
            if (_services is not null)
            {
                // Started, then the wiring here failed: log it, and stop the services (a clean exit, marker removed).
                _services.Log.Write($"app: start failed, {DiagnosticsFormat.ErrorSummary(e)}");
                _services.Dispose();
                _services = null;
            }
            _dispatcher.TryEnqueue(Exit);
            return;
        }

        try
        {
            _tray = new TrayIcon(
                _services.Settings, _services.Updates, _dispatcher, ShowSettings, ShowSettingsSection, CaptureScreenText,
                NewComposer, Shutdown, _services.Log.Write);
            _tray.SessionEnding += OnSessionEnding;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            // Without the icon, Settings is the only way to see PopGuy and to quit it: it opens now, and closing it quits.
            _services.Log.Write($"tray: not created, error {e.NativeErrorCode}");
#if HAS_UNO
            ShowFirstWindow(ShowSettings);
#else
            ShowSettings();
#endif
        }

#if HAS_UNO
        if (!_services.Settings.Current.HasOnboarded) ShowFirstWindow(ShowOnboarding);
#else
        if (!_services.Settings.Current.HasOnboarded) ShowOnboarding();
#endif
        else if (!_services.Settings.Current.ProviderAdoptionDone) _ = AdoptProviderOnLaunchAsync(_services);
    }

    /// <summary>
    /// The one-time launch pass of an existing install (GitHub issue #17): the actions on a provider that is not set up
    /// take the one that is. Not while the first-launch wizard is pending: it points the actions itself, and a later
    /// launch sets the flag. UI thread.
    /// </summary>
    private static Task AdoptProviderOnLaunchAsync(AppServices services) =>
        ProviderReadinessSnapshot.AdoptOnLaunchAsync(
            services.Settings, services.Credentials, services.LocalModels.Downloader, services.Log.Write);

#if HAS_UNO
    /// <summary>
    /// Uno paints a window made inside OnLaunched wrongly (blank, then no repaint); one dispatcher turn later it is
    /// fine. Linux only: a window made while the app runs (the tray, a later launch) is not affected.
    /// </summary>
    private void ShowFirstWindow(Action show)
    {
        // Kept in a field so it ticks; a second first window (tray failure, then the wizard) waits for the same turn.
        _firstWindowTimer ??= _dispatcher!.CreateTimer();
        _firstWindowTimer.Interval = TimeSpan.Zero;
        _firstWindowTimer.IsRepeating = false;
        _firstWindowTimer.Tick += (t, _) =>
        {
            t.Stop();
            show();
        };
        _firstWindowTimer.Start();
    }

    private DispatcherQueueTimer? _firstWindowTimer;

#endif
    /// <summary>A later launch redirected here (any thread, see Program): Settings comes to the front.</summary>
    internal void OnRelaunched()
    {
        // Window members are UI thread only; the dispatcher queue may be used from any thread.
        _dispatcher?.TryEnqueue(ShowSettings);
    }

    /// <summary>
    /// The tray icon, its Settings item, a later launch and the toolbar's Settings button: the one Settings window comes
    /// to the front, made first when none is open. UI thread.
    /// </summary>
    private void ShowSettings()
    {
        if (_shutDown || _services is null) return;
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_services);
            _settingsWindow.Closed += OnSettingsClosed;
        }
        _settingsWindow.Show();
    }

    /// <summary>
    /// The first-launch wizard, and Setup Guide (Settings → General): the one wizard comes to the front, made first
    /// when none is open. UI thread.
    /// </summary>
    private void ShowOnboarding()
    {
        if (_shutDown || _services is null) return;
        if (_onboardingWindow is null)
        {
            _onboardingWindow = new OnboardingWindow(_services, ShowSettings);
            _onboardingWindow.Closed += OnOnboardingClosed;
        }
        _onboardingWindow.Show();
    }

    /// <summary>The wizard closed, by Get Started or any other way: it is not shown at launch again (macOS hasOnboarded).</summary>
    private void OnOnboardingClosed(object sender, WindowEventArgs args)
    {
        if (_onboardingWindow is not null) _onboardingWindow.Closed -= OnOnboardingClosed;
        _onboardingWindow = null;
        if (_services is null || _services.Settings.Current.HasOnboarded) return;
        try
        {
            _services.Settings.Update(s => s with { HasOnboarded = true });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _services.Log.Write($"settings: hasOnboarded not saved, {e.GetType().Name}");
        }
    }

    /// <summary>
    /// The tray's History, About PopGuy and Capture Screen Text… (OCR off): Settings comes to the front on
    /// <paramref name="tag"/>'s page (see <see cref="SettingsWindow.SelectSection"/>). UI thread.
    /// </summary>
    private void ShowSettingsSection(string tag, bool focusOcrSection)
    {
        ShowSettings();
        _settingsWindow?.SelectSection(tag, focusOcrSection);
    }

    /// <summary>The Emoji Picker's gear: Settings comes to the front on the Emoji Picker page. UI thread.</summary>
    private void ShowEmojiPickerSettings() => ShowSettingsSection("EmojiPicker", focusOcrSection: false);

    /// <summary>The tray's Capture Screen Text… with OCR on. UI thread.</summary>
    private void CaptureScreenText()
    {
        if (!_shutDown) _services?.CaptureScreenText();
    }

    /// <summary>The tray's New Composer, for the window that was in front. UI thread.</summary>
    private void NewComposer(nint sourceHwnd, bool allowSubmit)
    {
        if (!_shutDown) _services?.NewComposer(sourceHwnd, allowSubmit);
    }

    /// <summary>Settings closed: PopGuy runs on in the tray (it quits only from Quit PopGuy, or here without a tray icon).</summary>
    private void OnSettingsClosed(object sender, WindowEventArgs args)
    {
        if (_settingsWindow is not null) _settingsWindow.Closed -= OnSettingsClosed;
        _settingsWindow = null;
        if (_tray is null) Shutdown();
    }

    /// <summary>
    /// Quit PopGuy (tray), or closing Settings without a tray icon: closes Settings (its frame is saved), removes the
    /// tray icon, stops the services (history flushed), then exits. UI thread, never inside the tray icon's window
    /// procedure; once.
    /// </summary>
    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Closed -= OnSettingsClosed;
            _settingsWindow.Close();
            _settingsWindow = null;
        }
        // Quitting is not finishing: a first-launch wizard closed this way shows again at the next launch (macOS).
        if (_onboardingWindow is not null)
        {
            _onboardingWindow.Closed -= OnOnboardingClosed;
            _onboardingWindow.Close();
            _onboardingWindow = null;
        }
        if (_services is not null)
        {
            _services.SettingsRequested -= ShowSettings;
            _services.SetupGuideRequested -= ShowOnboarding;
            _services.EmojiSettingsRequested -= ShowEmojiPickerSettings;
            _services.Updates.ExitRequested -= Shutdown;
        }
        UnhandledException -= OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnFatalException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        if (_tray is not null) _tray.SessionEnding -= OnSessionEnding;
        _tray?.Dispose();
        _tray = null;
        _services?.Dispose();
        _services = null;
        // Explicit shutdown mode: nothing else ends the process.
        Exit();
    }

    /// <summary>Sign-out, shutdown or restart: the process may end once this returns, so the services stop now.</summary>
    private void OnSessionEnding()
    {
        _services?.Dispose();
        _services = null;
        // A sign-out ends the process before this runs; an installer closing the app (Restart Manager) does not, and
        // PopGuy must then exit instead of staying in the tray with no services.
        _dispatcher?.TryEnqueue(Shutdown);
    }

    /// <summary>
    /// The framework's message and the stack: an error raised inside the XAML framework names only a parameter. The log
    /// scrubs both messages; a provider error's can hold a response body, so it is reduced to its summary. Any thread
    /// (as the two handlers below): the services may already be gone at exit.
    /// </summary>
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var exception = Unwrapped(e.Exception);
        var detail = exception is PopGuy.Core.Providers.ProviderError
            ? DiagnosticsFormat.ErrorSummary(exception)
            : $"{exception.GetType().Name} 0x{exception.HResult:X8} {exception.Message} | {e.Message}";
        WriteCrash($"app: unhandled: {detail}", exception);
    }

    /// <summary>
    /// The process ends after this: the session marker stays, so the next launch logs that this run did not exit
    /// cleanly.
    /// </summary>
    private void OnFatalException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            var inner = Unwrapped(exception);
            WriteCrash($"app: fatal unhandled: {DiagnosticsFormat.ErrorSummary(inner)}", inner);
        }
        else
        {
            _services?.Log.Write($"app: fatal unhandled: {e.ExceptionObject?.GetType().Name ?? "null"}");
        }
    }

    /// <summary>A faulted task nobody awaited, found by the finalizer: logged, never fatal (not observed here).</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var inner = Unwrapped(e.Exception);
        WriteCrash($"app: unobserved task exception (non-fatal): {DiagnosticsFormat.ErrorSummary(inner)}", inner);
    }

    /// <summary>An <see cref="AggregateException"/>'s first inner exception (flattened), else the exception itself.</summary>
    private static Exception Unwrapped(Exception exception) =>
        exception is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.FirstOrDefault() ?? exception : exception;

    /// <summary>
    /// <paramref name="head"/>, then <paramref name="exception"/>'s stack one frame per line (the log flattens a
    /// message to one line), at most <see cref="MaxStackFrames"/>.
    /// </summary>
    private void WriteCrash(string head, Exception exception)
    {
        if (_services?.Log is not { } log) return;
        log.Write(head);
        var frames = exception.StackTrace?.Split(
            '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
        foreach (var frame in frames.Take(MaxStackFrames)) log.Write($"app: stack {frame}");
        if (frames.Length > MaxStackFrames) log.Write($"app: stack ({frames.Length - MaxStackFrames} more frames)");
    }

#if DEBUG
    // Phase 2 gate: the VM reads this file to check the process architecture of the installed build.
    private static void WriteLaunchProbe()
    {
        try
        {
            var probes = Path.Combine(DataRoot, "Probes");
            Directory.CreateDirectory(probes);
            var probe = new Dictionary<string, string>
            {
                ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
                ["osVersion"] = Environment.OSVersion.VersionString,
                ["version"] = Version,
            };
            File.WriteAllText(
                Path.Combine(probes, "hello.json"),
                JsonSerializer.Serialize(probe, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Launch probe failed: {DiagnosticsFormat.ErrorSummary(ex)}");
        }
    }
#endif
}
