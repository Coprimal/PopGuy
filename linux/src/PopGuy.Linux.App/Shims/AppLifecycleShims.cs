// Linux shims: Microsoft.Windows.AppLifecycle (WinAppSDK) has no Uno counterpart. The shared Program.cs that uses it is
// not linked (the head has its own), so this keeps the API the Windows entry point and later Linux code share.
// AppInstance is the single-instance hand-over over the session bus; DesktopRegistration is the .desktop entry and the
// portal app id the GNOME portals need.
using PopGuy.Linux.Core.SystemServices;
using PopGuy.Platform.Interop;
using Tmds.DBus.Protocol;
using Windows.Foundation;

namespace Microsoft.Windows.AppLifecycle
{
    /// <summary>The arguments of one activation (a launch or a redirected launch): the command-line arguments.</summary>
    internal sealed class AppActivationArguments
    {
        public AppActivationArguments(IReadOnlyList<string> args) => Args = args;

        public IReadOnlyList<string> Args { get; }
    }

    /// <summary>
    /// AppInstance over the session bus: the first process owns the well-known name <c>dinh.thi.PopGuy</c> and serves
    /// <c>dinh.thi.PopGuy.App.Activate(as)</c> at <c>/dinh/thi/PopGuy</c>; a later launch finds the name taken and calls
    /// Activate with its arguments, then exits. The session bus delivers only calls from the same user, and what arrives is
    /// still untrusted: count and length are capped, and the arguments are only handed to <see cref="Activated"/>. With no
    /// session bus every process is its own main instance (no hand-over).
    /// </summary>
    internal sealed class AppInstance
    {
        internal const string BusName = "dinh.thi.PopGuy";
        internal const string ObjectPath = "/dinh/thi/PopGuy";
        internal const string Interface = "dinh.thi.PopGuy.App";
        internal const int MaxArgs = 64;
        internal const int MaxArgLength = 4096;

        private static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(1500);
        private static readonly AppInstance Self = new(null, 0, isCurrent: true);

        private readonly DBusConnection? _bus;

        private AppInstance(DBusConnection? bus, int processId, bool isCurrent)
        {
            _bus = bus;
            ProcessId = processId;
            IsCurrent = isCurrent;
        }

        public bool IsCurrent { get; }

        public int ProcessId { get; }

        /// <summary>A later launch handed its arguments to this process (on a thread-pool thread).</summary>
        public event EventHandler<AppActivationArguments>? Activated;

        /// <summary>The instance owning the well-known name: this process when it got the name (or there is no bus),
        /// otherwise a handle on the running one. The key is the Windows API's; the bus name is fixed.</summary>
        public static AppInstance FindOrRegisterForKey(string key)
        {
            if (!OperatingSystem.IsLinux()) return Self;
            try
            {
                return Task.Run(RegisterAsync).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                return Self;
            }
        }

        public static AppInstance GetCurrent() => Self;

        public AppActivationArguments GetActivatedEventArgs() =>
            new(Cap(Environment.GetCommandLineArgs().Skip(1)).ToList());

        /// <summary>Calls Activate on the running instance; a failure is thrown to the caller as the Windows API does.</summary>
        public IAsyncAction RedirectActivationToAsync(AppActivationArguments args) =>
            RedirectAsync(args).AsAsyncAction();

        private async Task RedirectAsync(AppActivationArguments args)
        {
            if (_bus is null) throw new InvalidOperationException("No running instance to hand over to.");
            var list = Cap(args.Args).ToArray();
            var result = await DBus.CallAsync(_bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(BusName, ObjectPath, Interface, "Activate", "as", MessageFlags.None);
                w.WriteArray(list);
            }, static (_, _) => true, CallTimeout, CancellationToken.None).ConfigureAwait(false);
            if (!result.Ok) throw new InvalidOperationException($"The running instance did not take the activation ({result.Outcome}).");
        }

        private static async Task<AppInstance> RegisterAsync()
        {
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is null) return Self;
            bool owned;
            try
            {
                // RequestNameOptions.None: neither allow replacement nor replace the owner (Default does both).
                owned = await bus.TryRequestNameAsync(BusName, RequestNameOptions.None).AsTask()
                    .WaitAsync(CallTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return Self;
            }
            if (owned)
            {
                bus.AddMethodHandler(new ActivateHandler(Self));
                return Self;
            }
            return new AppInstance(bus, await OwnerPidAsync(bus).ConfigureAwait(false), isCurrent: false);
        }

        /// <summary>The owner's process id from the bus daemon; 0 when it does not say.</summary>
        private static async Task<int> OwnerPidAsync(DBusConnection bus)
        {
            var result = await DBus.CallAsync(bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                    "GetConnectionUnixProcessID", "s", MessageFlags.None);
                w.WriteString(BusName);
            }, static (m, _) => m.GetBodyReader().ReadUInt32(), CallTimeout, CancellationToken.None).ConfigureAwait(false);
            return result.Ok && result.Value <= int.MaxValue ? (int)result.Value : 0;
        }

        /// <summary>At most <see cref="MaxArgs"/> arguments, each at most <see cref="MaxArgLength"/> chars (longer ones are dropped).</summary>
        private static IEnumerable<string> Cap(IEnumerable<string> args) =>
            args.Where(a => a.Length <= MaxArgLength).Take(MaxArgs);

        private void Raise(AppActivationArguments args) =>
            _ = Task.Run(() =>
            {
                try
                {
                    Activated?.Invoke(this, args);
                }
                catch (Exception)
                {
                    // A handler failure must not take the bus connection's reader down.
                }
            });

        private sealed class ActivateHandler(AppInstance owner) : IPathMethodHandler
        {
            public string Path => ObjectPath;

            public bool HandlesChildPaths => false;

            public ValueTask HandleMethodAsync(MethodContext context)
            {
                var request = context.Request;
                if (request.InterfaceAsString != Interface || request.MemberAsString != "Activate"
                    || request.SignatureAsString != "as")
                {
                    context.ReplyUnknownMethodError();
                    return default;
                }
                var args = new List<string>();
                var reader = request.GetBodyReader();
                var array = reader.ReadArrayStart(DBusType.String);
                while (reader.HasNext(array))
                {
                    var value = reader.ReadString();
                    // Count and length caps; the array end is still read past so the message stays well-formed.
                    if (args.Count < MaxArgs && value.Length <= MaxArgLength) args.Add(value);
                }
                using (var writer = context.CreateReplyWriter(null))
                    context.Reply(writer.CreateMessage());
                owner.Raise(new AppActivationArguments(args));
                return default;
            }
        }
    }
}

namespace PopGuy.Linux
{
    /// <summary>
    /// The user .desktop entry and the portal app id. The portals refuse an app without an app id ("An app id is
    /// required") and the portal Registry needs the .desktop file to exist (spike 2.4), so a trusted AppImage run writes
    /// <c>~/.local/share/applications/dinh.thi.PopGuy.desktop</c> (Exec= the AppImage, quoted by <see cref="DesktopExec"/>)
    /// and registers the id. An untrusted <c>$APPIMAGE</c> (<see cref="AppImageTrust"/>) writes nothing. Best effort:
    /// nothing here throws.
    /// </summary>
    internal static class DesktopRegistration
    {
        internal const string AppId = "dinh.thi.PopGuy";

        private static readonly TimeSpan CallTimeout = TimeSpan.FromMilliseconds(1500);

        public static async Task RegisterAsync()
        {
            if (!OperatingSystem.IsLinux()) return;
            try
            {
                var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
                if (!AppImageTrust.IsTrusted(appImage, Environment.GetEnvironmentVariable("APPDIR"), Environment.ProcessPath))
                    return;
                WriteDesktopFile(appImage!);
                await RegisterWithPortalAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // No entry or no portal: the toolbar still works, only the GNOME portals lack an app id.
            }
        }

        private static void WriteDesktopFile(string appImage)
        {
            var content = "[Desktop Entry]\nType=Application\nName=PopGuy\n"
                + $"Exec={DesktopExec.Quote(appImage)}\nIcon=dinh.thi.PopGuy\nTerminal=false\nNoDisplay=true\n";
            var dir = Path.Combine(DataHome(), "applications");
            var file = Path.Combine(dir, AppId + ".desktop");
            if (File.Exists(file) && File.ReadAllText(file) == content) return;
            Directory.CreateDirectory(dir);
            var temp = file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, content);
            File.Move(temp, file, overwrite: true);
        }

        private static string DataHome()
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            return !string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        /// <summary>org.freedesktop.host.portal.Registry.Register(app id, {}) on the session bus.</summary>
        private static async Task RegisterWithPortalAsync()
        {
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is null) return;
            await DBus.CallAsync(bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/host/portal/Registry",
                    "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
                w.WriteString(AppId);
                w.WriteDictionary(new Dictionary<string, VariantValue>());
            }, static (_, _) => true, CallTimeout, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
