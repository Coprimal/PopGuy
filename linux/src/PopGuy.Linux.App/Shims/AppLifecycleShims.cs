// Linux shims: Microsoft.Windows.AppLifecycle (WinAppSDK) has no Uno counterpart. The shared Program.cs that uses it is
// not linked (the head has its own), so this keeps the API the Windows entry point and later Linux code share.
using Windows.Foundation;

namespace Microsoft.Windows.AppLifecycle
{
    /// <summary>The arguments of one activation (a launch or a redirected launch). Empty on Linux.</summary>
    internal sealed class AppActivationArguments
    {
    }

    /// <summary>
    /// AppInstance: this process is always the main instance. LINUX-STUB: 12.3 (single instance over the session bus or a
    /// unix socket replaces this).
    /// </summary>
    internal sealed class AppInstance
    {
        private static readonly AppInstance Current = new();

        public bool IsCurrent => true;

        public int ProcessId => Environment.ProcessId;

#pragma warning disable CS0067 // Raised by the real single-instance hand-over (12.3).
        public event EventHandler<AppActivationArguments>? Activated;
#pragma warning restore CS0067

        public static AppInstance FindOrRegisterForKey(string key) => Current;

        public static AppInstance GetCurrent() => Current;

        public AppActivationArguments GetActivatedEventArgs() => new();

        public IAsyncAction RedirectActivationToAsync(AppActivationArguments args) => Task.CompletedTask.AsAsyncAction();
    }
}
