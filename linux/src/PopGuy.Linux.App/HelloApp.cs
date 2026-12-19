using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PopGuy.App;

/// <summary>
/// The Phase 1 hello app: one window saying "PopGuy for Linux", the version and the session type. With --smoke (every
/// build configuration) it prints "smoke: ready" and exits 0 once the window's content is loaded, polled on a 100 ms
/// timer, not Activated (the smoke runs under Xvfb with no window manager); after 60 s it names the missing step and
/// exits 1.
/// </summary>
public sealed class HelloApp(bool smoke) : Application
{
    private static readonly TimeSpan SmokeTimeout = TimeSpan.FromSeconds(60);

    private Window? _window;
    private DispatcherQueueTimer? _poll;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var version = typeof(HelloApp).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") is { Length: > 0 } s ? s : "unknown";
        _window = new Window
        {
            Title = "PopGuy",
            Content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "PopGuy for Linux", FontSize = 28 },
                    new TextBlock { Text = $"Version {version}" },
                    new TextBlock { Text = $"Session type: {session}" },
                },
            },
        };
        _window.Activate();
        if (smoke) StartSmokePoll();
    }

    private void StartSmokePoll()
    {
        var started = DateTime.UtcNow;
        _poll = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _poll.Interval = TimeSpan.FromMilliseconds(100);
        _poll.Tick += (_, _) =>
        {
            if (_window?.Content is FrameworkElement { IsLoaded: true })
            {
                _poll.Stop();
                Console.WriteLine("smoke: ready");
                Console.Out.Flush();
                Environment.Exit(0);
            }
            if (DateTime.UtcNow - started < SmokeTimeout) return;
            _poll.Stop();
            Console.WriteLine(_window is null
                ? "smoke: timeout: the window was not created"
                : _window.Content is null
                    ? "smoke: timeout: the window has no content"
                    : "smoke: timeout: the window content never loaded (IsLoaded is false)");
            Console.Out.Flush();
            Environment.Exit(1);
        };
        _poll.Start();
    }
}
