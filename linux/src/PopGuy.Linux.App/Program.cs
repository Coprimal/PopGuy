using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Uno.UI.Hosting;

namespace PopGuy.Linux
{
    internal static class Program
    {
        /// <summary>
        /// The Linux entry point (the Windows one is not linked: Velopack, AppInstance and WinRT start-up are Windows-only;
        /// single instance goes over the session bus, see the AppInstance shim). The App reads the command line through
        /// <c>Environment.GetCommandLineArgs</c>, as on Windows, so the arguments reach it without being handed over.
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            // Uno on Xorg repaints only after the next input event unless it repaints in full (spike 2.2, about 18 % of one
            // core idle). Read when the host starts: set it first, unless the user already chose a value.
            if (Environment.GetEnvironmentVariable("UNO_FORCE_FULL_REPAINT") is null)
                Environment.SetEnvironmentVariable("UNO_FORCE_FULL_REPAINT", "1");
            PopGuy.Shims.X11Wiring.Install();
            var smoke = args.Contains("--smoke");
            // Owning the well-known bus name is how the GNOME helper recognises the running app (12.3); the .desktop
            // entry and the portal app id (AppImage runs only) follow, before the first hotkey or tray registration.
            if (!smoke && OperatingSystem.IsLinux())
            {
                // A relaunch after an update (--wait-pid <pid>) first waits up to 10 s for the old process to exit, so this
                // process, not the old one, owns the bus name.
                // It never redirects: the old process is quitting, so handing over to it would leave no PopGuy running.
                var previous = PopGuy.Linux.Core.Update.UpdateInstall.ParseWaitPid(
                    Environment.GetCommandLineArgs(), Environment.ProcessId);
                if (previous is { } pid)
                    PopGuy.Linux.Core.Update.UpdateInstall.WaitForExit(pid, TimeSpan.FromSeconds(10));
                var owner = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey("PopGuy");
                if (!owner.IsCurrent && previous is null && !IsHarnessRun(args))
                {
                    RedirectTo(owner);
                    return;
                }
                if (owner.IsCurrent) owner.Activated += (_, _) => _app?.OnRelaunched();
                _ = PopGuy.Linux.DesktopRegistration.RegisterAsync();
                _ = Task.Run(PopGuy.Composer.CommandInstaller.RefreshIfInstalled);
            }
            var host = UnoPlatformHostBuilder.Create()
                .App(() => _app = smoke ? new SmokeApp() : new PopGuy.App())
                .UseX11()
                .Build();
            host.Run();
        }

        /// <summary>How long a second launch waits for the running instance to take its activation (Windows' value).</summary>
        private static readonly TimeSpan RedirectTimeout = TimeSpan.FromSeconds(5);

        /// <summary>The application, for later launches (their activation arrives on a thread-pool thread).</summary>
        private static volatile PopGuy.App? _app;

        /// <summary>
        /// A later launch hands its arguments to the running instance (which brings Settings to the front) and exits,
        /// also when the hand-over fails: a second resident PopGuy would double every hotkey and selection hook.
        /// </summary>
        private static void RedirectTo(Microsoft.Windows.AppLifecycle.AppInstance owner)
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            try
            {
                Task.Run(() => owner.RedirectActivationToAsync(activation).AsTask()).Wait(RedirectTimeout);
            }
            catch (AggregateException)
            {
                // The running instance did not take it: exit anyway.
            }
        }

        /// <summary>
        /// DEBUG harness runs (any argument starting with "--", as on Windows) keep running beside the resident instance:
        /// an <c>--import-key</c> that redirected would exit without importing. They still own the bus name when it is free.
        /// </summary>
        private static bool IsHarnessRun(string[] args)
        {
#if DEBUG
            return args.Any(a => a.StartsWith("--", StringComparison.Ordinal));
#else
            return false;
#endif
        }
    }

    /// <summary>
    /// --smoke (every build configuration, linux/scripts/buildvm.sh smoke): the real App, which prints its ready line and
    /// exits 0 once its normal start-up has finished: services started (settings loaded, the toolbar host created inside
    /// <c>AppServices.Start</c>), the tray created or its failure handled, and, when the launch opened a window (the
    /// onboarding wizard on a fresh profile, or Settings when the tray failed), that window's content raised Loaded. Polled
    /// on a 100 ms timer, not Activated: the smoke runs under Xvfb with no window manager. A launch that opens no window is
    /// ready right after the tray step. After 60 s it names the missing step and exits 1.
    /// It ends through the App's own Quit path (services and windows stopped, then the Uno application exits and Main
    /// returns). A bare <c>Environment.Exit</c> from the timer tick segfaulted about half the runs: the runtime tore the
    /// process down while the services' and Uno's native threads were still running.
    /// </summary>
    internal sealed class SmokeApp : PopGuy.App
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

        private DispatcherQueueTimer? _poll;

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            var started = DateTime.UtcNow;
            try
            {
                base.OnLaunched(args);
            }
            catch (Exception e)
            {
                Fail($"smoke: failed in App.OnLaunched: {e}");
                return;
            }
            if (!SmokeServicesStarted)
            {
                Fail("smoke: failed: the services did not start (see the log)");
                return;
            }
            if (!SmokeSettingsLoaded)
            {
                Fail("smoke: failed: the settings were not loaded");
                return;
            }

            _poll = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _poll.Interval = TimeSpan.FromMilliseconds(100);
            _poll.Tick += (_, _) => Poll(started);
            _poll.Start();
        }

        private void Poll(DateTime started)
        {
            var window = SmokeLaunchWindow;
            if (window is null || window.Content is FrameworkElement { IsLoaded: true })
            {
                _poll?.Stop();
                Console.WriteLine("smoke: ready");
                Console.Out.Flush();
                SmokeQuit();
                return;
            }
            if (DateTime.UtcNow - started < Timeout) return;
            _poll?.Stop();
            Fail(window.Content is null
                ? "smoke: timeout: missing step: the launch window has no content"
                : "smoke: timeout: missing step: the launch window's content never raised Loaded (IsLoaded is false)");
        }

        private void Fail(string message)
        {
            Console.WriteLine(message);
            Console.Out.Flush();
            Environment.ExitCode = 1;
            SmokeQuit();
        }
    }
}

namespace PopGuy
{
    public partial class App
    {
        /// <summary>The window the launch opened (the wizard first, else Settings after a tray failure), or null.</summary>
        private protected Window? SmokeLaunchWindow => (Window?)_onboardingWindow ?? _settingsWindow;

        private protected void SmokeQuit() => Shutdown();

        private protected bool SmokeServicesStarted => _services is not null;

        private protected bool SmokeSettingsLoaded => _services?.Settings.Current is not null;
    }
}
