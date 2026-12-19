// Linux twin of windows/src/PopGuy.App/Debug/Probes.cs (DEBUG only; --smoke lives in Program.cs for every
// configuration). Keeps what the shared App calls (Probes.TryStart, SelfTestToolbarRequested, SelfTestText, SpeakProbe)
// with the same names and signatures, and carries the harnesses the Linux VM QA uses: --import-key, --seed-settings,
// --open-settings, --dump-ui-text. Everything is written through ProbeLog (Probes/<area>-<date>.jsonl under the data
// directory). Selected text, keys and URLs are never written; the one carve-out is --dump-ui-text, which writes the
// static UI strings of the windows.
#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PopGuy.Controls;
using PopGuy.Core;
using PopGuy.Core.Actions;
using PopGuy.Core.Json;
using PopGuy.Core.Secrets;
using PopGuy.Core.Settings;
using PopGuy.Core.Speak;
using PopGuy.Core.Toolbar;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Platform.SystemServices;

namespace PopGuy.Debug
{
    /// <summary>
    /// DEBUG harnesses. Exiting ones (<c>--import-key &lt;provider|tts:raw&gt; &lt;path&gt;</c>, <c>--seed-settings
    /// &lt;provider&gt; &lt;model&gt; [baseUrl] [--on-select] [--double-click &lt;action&gt;]</c>) run instead of the usual start,
    /// with the Windows harness's semantics, and exit 0 or 1. Resident ones start the app as usual: <c>--open-settings</c>
    /// opens Settings at start, skipping the first-launch wizard; <c>--dump-ui-text</c> walks the wizard, every Settings
    /// page and the toolbar, writes their static UI strings to the <c>uitext</c> probe log, and exits;
    /// <c>--selftest-toolbar</c> shows a canned toolbar result (see <c>App.OnLaunched</c>).
    /// </summary>
    internal static class Probes
    {
        /// <summary>A key file larger than this is refused before it is read.</summary>
        private const int MaxKeyFileBytes = 64 * 1024;

        /// <summary>The <c>--selftest-toolbar</c> result: several lines, one long enough to wrap.</summary>
        internal const string SelfTestText =
            "PopGuy toolbar self-test.\n" +
            "This is a canned result: no provider was called and nothing goes to history.\n\n" +
            "This paragraph is long on purpose, so the result area has to wrap it across several lines and the toolbar has " +
            "to grow to fit it without cutting anything off.\n" +
            "Last line.";

        /// <summary>The command line asks for the toolbar self-test.</summary>
        internal static bool SelfTestToolbarRequested => Environment.GetCommandLineArgs().Contains("--selftest-toolbar");

        /// <summary>
        /// Starts the harness the process's command line asks for and calls <paramref name="exit"/> on this (UI) thread
        /// when an exiting one ends. False when the app is to start as usual (also for the resident harnesses, which
        /// act after the launch).
        /// </summary>
        internal static bool TryStart(Action exit)
        {
            var args = Environment.GetCommandLineArgs();
            var importKey = Array.IndexOf(args, "--import-key");
            var seedSettings = Array.IndexOf(args, "--seed-settings");
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            if (importKey < 0 && seedSettings < 0)
            {
                StartResident(args, dispatcher, exit);
                return false;
            }

            void Finish(int code) => dispatcher.TryEnqueue(() =>
            {
                Environment.ExitCode = code;
                exit();
            });
            try
            {
                Finish(importKey >= 0 ? ImportKey(args, importKey) : SeedSettings(args, seedSettings));
            }
            catch (Exception e)
            {
                Write("error", new() { ["error"] = e.GetType().Name });
                Finish(1);
            }
            return true;
        }

        /// <summary>One JSON line to the probe log of <paramref name="area"/>; never throws.</summary>
        internal static void Write(string area, Dictionary<string, object?> fields)
        {
            try
            {
                ProbeLog.Write(area, fields);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"PopGuy probe log write failed: {e.GetType().Name}");
            }
        }

        private static void StartResident(string[] args, DispatcherQueue dispatcher, Action exit)
        {
            var dump = args.Contains("--dump-ui-text");
            if (!dump && !args.Contains("--open-settings")) return;
            if (!dump) MarkOnboarded();
            // Runs once OnLaunched has returned: the services, the tray and the first-launch wizard exist by then.
            dispatcher.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                var app = (PopGuy.App)Application.Current;
                if (!dump)
                {
                    app.ProbeShowSettings();
                    return;
                }
                try
                {
                    var count = await UiTextDump.RunAsync(app, dispatcher);
                    Write("uitext", new() { ["event"] = "done", ["strings"] = count });
                    Environment.ExitCode = 0;
                }
                catch (Exception e)
                {
                    Write("uitext", new() { ["event"] = "failed", ["error"] = e.GetType().Name });
                    Environment.ExitCode = 1;
                }
                exit();
            });
        }

        /// <summary>--open-settings: the wizard is for a fresh profile, so the flag it sets is set before the start.</summary>
        private static void MarkOnboarded()
        {
            try
            {
                new SettingsStore(AppPaths.Resolve()).Update(s => s with { HasOnboarded = true });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Write("open-settings", new() { ["event"] = "onboardedNotSaved", ["error"] = e.GetType().Name });
            }
        }

        /// <summary>
        /// <c>--import-key</c>: the file's UTF-8 text without a BOM and surrounding whitespace, saved at
        /// <see cref="SecretIds.Provider"/> (or <see cref="SecretIds.Tts"/> for <c>tts:&lt;raw&gt;</c>). Reports
        /// <c>imported &lt;provider&gt;</c>, or only the error kind: never the key, its length or the file's contents.
        /// </summary>
        private static int ImportKey(string[] args, int index)
        {
            const string Name = "import-key";
            var raw = ArgAt(args, index + 1);
            var path = ArgAt(args, index + 2);
            if (raw is null || path is null) return Report(Name, "usage: --import-key <provider|tts:raw> <path>", 1);
            string? id = raw.StartsWith("tts:", StringComparison.Ordinal)
                ? RawValueEnumConverter<TtsProviderKind>.TryParse(raw[4..], out var tts) ? SecretIds.Tts(tts) : null
                : RawValueEnumConverter<ProviderKind>.TryParse(raw, out var kind) ? SecretIds.Provider(kind) : null;
            if (id is null) return Report(Name, "unknownProvider", 1);

            byte[]? bytes = null;
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) return Report(Name, "fileMissing", 1);
                if (file.Length > MaxKeyFileBytes) return Report(Name, "tooLarge", 1);
                bytes = File.ReadAllBytes(path);
                var text = bytes.AsSpan();
                if (text.StartsWith(Encoding.UTF8.Preamble)) text = text[Encoding.UTF8.Preamble.Length..];
                // Trimmed as bytes, so the key exists as one string only.
                text = text.Trim(" \t\r\n"u8);
                if (text.IsEmpty) return Report(Name, "empty", 1);
                var key = Encoding.UTF8.GetString(text);
                if (Encoding.UTF8.GetByteCount(key) > CredentialStore.MaxSecretBytes) return Report(Name, "tooLarge", 1);
                new CredentialStore().Set(id, key);
                return Report(Name, $"imported {raw}", 0);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return Report(Name, "fileMissing", 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Report(Name, "fileUnreadable", 1);
            }
            catch (Exception e)
            {
                // The key store's own failure (a locked keyring, no D-Bus): its type only.
                return Report(Name, $"credWriteFailed {e.GetType().Name}", 1);
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }

        /// <summary>
        /// <c>--seed-settings</c>: Improve, Shorten, Proofread, Translate and Prompt get the provider and model (their tone
        /// and custom prompt stay); the base URL, when given, becomes the Custom or Ollama one (ignored for other
        /// providers). <c>--on-select</c> turns on Show on Text Selection; <c>--double-click &lt;action&gt;</c> (a built-in's
        /// raw id, e.g. <c>improve</c>) turns on Show on Double-Click and assigns that action. Neither turns anything off.
        /// </summary>
        private static int SeedSettings(string[] args, int index)
        {
            const string Name = "seed-settings";
            const string Usage = "usage: --seed-settings <provider> <model> [baseUrl] [--on-select] [--double-click <action>]";
            var raw = ArgAt(args, index + 1);
            var baseUrl = ArgAt(args, index + 3);
            if (raw is null || ArgAt(args, index + 2) is not { Length: > 0 } model) return Report(Name, Usage, 1);
            if (!RawValueEnumConverter<ProviderKind>.TryParse(raw, out var kind)) return Report(Name, "unknownProvider", 1);
            var onSelect = Array.IndexOf(args, "--on-select") >= 0;
            var doubleClickIndex = Array.IndexOf(args, "--double-click");
            var action = doubleClickIndex >= 0 ? ArgAt(args, doubleClickIndex + 1) : null;
            ActionIdentifier? doubleClick = null;
            if (doubleClickIndex >= 0)
            {
                if (action is null) return Report(Name, Usage, 1);
                if (!RawValueEnumConverter<ActionKind>.TryParse(action, out var actionKind)) return Report(Name, "unknownAction", 1);
                doubleClick = ActionIdentifier.Builtin(actionKind);
            }

            ActionConfig Seeded(ActionConfig config) => config with { ProviderKind = kind, Model = model };
            try
            {
                new SettingsStore(AppPaths.Resolve()).Update(s =>
                {
                    var seeded = s with
                    {
                        ImproveConfig = Seeded(s.ImproveConfig),
                        ShortenConfig = Seeded(s.ShortenConfig),
                        ProofreadConfig = Seeded(s.ProofreadConfig),
                        TranslateConfig = Seeded(s.TranslateConfig),
                        PromptConfig = Seeded(s.PromptConfig),
                    };
                    if (onSelect) seeded = seeded with { TriggerOnSelectEnabled = true };
                    if (doubleClick is not null)
                        seeded = seeded with { TriggerDoubleClickEnabled = true, DoubleClickAssignedAction = doubleClick };
                    return (baseUrl, kind) switch
                    {
                        ({ } url, ProviderKind.Custom) => seeded with { CustomBaseUrl = url },
                        ({ } url, ProviderKind.Ollama) => seeded with { OllamaBaseUrl = url },
                        _ => seeded,
                    };
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Report(Name, $"settingsWriteFailed {e.GetType().Name}", 1);
            }
            var triggers = (onSelect ? ", onSelect" : "") + (doubleClick is null ? "" : $", doubleClick {action}");
            return Report(Name, $"seeded {raw} {model}{triggers}", 0);
        }

        /// <summary>The argument at <paramref name="index"/>, or null when there is none (or it is the next "--" option).</summary>
        private static string? ArgAt(string[] args, int index) =>
            index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal) ? args[index] : null;

        /// <summary>Writes <paramref name="line"/> to stdout and the probe log of <paramref name="name"/>; returns <paramref name="code"/>.</summary>
        private static int Report(string name, string line, int code)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
            Write(name, new() { ["status"] = line, ["code"] = code });
            return code;
        }
    }

    /// <summary>
    /// The Speak trail for the VM QA, to the <c>speak</c> probe log. It wraps the audio player: Open, Playing (audible, with
    /// the time it took), then Ended, Stopped (cancelled: a Stop, a new Speak or the start timeout; <c>started</c> tells
    /// which side of the start) or Failed; and it follows the coordinator: Loading (the selected engine, the text's length)
    /// and Idle (fallback, replay, the time since Loading). Never the text or a key. Any thread.
    /// </summary>
    internal sealed class SpeakProbe(IAudioPlayback inner, Func<SpeakEngineSelection> selectedEngine) : IAudioPlayback
    {
        private readonly Lock _gate = new();
        private SpeakCoordinator? _coordinator;
        private SpeakPhase _phase;
        private long _loadingAt;

        /// <summary>Follows the coordinator's phase (Loading and Idle; Playing comes from the player).</summary>
        public void Watch(SpeakCoordinator coordinator)
        {
            _coordinator = coordinator;
            coordinator.Changed += OnChanged;
        }

        public async Task PlayAsync(Stream audio, string contentType, Action started, CancellationToken ct)
        {
            var kind = contentType == AudioContentTypes.Wav ? "system" : "cloud";
            var opened = Stopwatch.GetTimestamp();
            long playingAt = 0;
            Write(new() { ["event"] = "Open", ["audio"] = kind, ["bytes"] = audio.CanSeek ? audio.Length : -1 });
            try
            {
                await inner.PlayAsync(audio, contentType, () =>
                {
                    Interlocked.Exchange(ref playingAt, Stopwatch.GetTimestamp());
                    Write(new() { ["event"] = "Playing", ["audio"] = kind, ["startMs"] = Ms(opened) });
                    started();
                }, ct);
                Write(new() { ["event"] = "Ended", ["audio"] = kind, ["playedMs"] = Ms(Interlocked.Read(ref playingAt)) });
            }
            catch (OperationCanceledException)
            {
                var at = Interlocked.Read(ref playingAt);
                Write(new() { ["event"] = "Stopped", ["audio"] = kind, ["started"] = at != 0, ["ms"] = Ms(at != 0 ? at : opened) });
                throw;
            }
            catch (Exception e)
            {
                var at = Interlocked.Read(ref playingAt);
                Write(new()
                {
                    ["event"] = "Failed", ["audio"] = kind, ["started"] = at != 0, ["ms"] = Ms(at != 0 ? at : opened),
                    ["error"] = e.GetType().Name,
                });
                throw;
            }
        }

        private void OnChanged()
        {
            if (_coordinator is not { } coordinator) return;
            var phase = coordinator.Phase;
            SpeakPhase previous;
            long loadingAt;
            lock (_gate)
            {
                if (phase == _phase || phase == SpeakPhase.Playing)
                {
                    if (phase == SpeakPhase.Playing) _phase = phase;
                    return;
                }
                previous = _phase;
                _phase = phase;
                if (phase == SpeakPhase.Loading) _loadingAt = Stopwatch.GetTimestamp();
                loadingAt = _loadingAt;
            }
            if (phase == SpeakPhase.Loading)
            {
                var engine = selectedEngine();
                Write(new()
                {
                    ["event"] = "Loading",
                    ["engine"] = engine.CloudProvider is { } k ? "cloud:" + RawValueEnumConverter<TtsProviderKind>.ToRaw(k) : "system",
                    ["chars"] = coordinator.LastSpokenText?.Length ?? 0,
                });
                return;
            }
            Write(new()
            {
                ["event"] = "Idle", ["from"] = previous.ToString(), ["fellBack"] = coordinator.DidFallBackToSystem,
                ["canReplay"] = coordinator.CanReplay, ["ms"] = Ms(loadingAt),
            });
        }

        private static long Ms(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

        private static void Write(Dictionary<string, object?> record) => Probes.Write("speak", record);
    }

    /// <summary>
    /// --dump-ui-text: the first-launch wizard (when the profile is fresh), each Settings page and the toolbar, walked
    /// through the visual tree and the flyouts hanging off it. Writes every static string (text blocks, content and
    /// header strings, placeholders, menu items, hover tooltips) to the <c>uitext</c> probe log. It skips the History
    /// page's items and every TextBox, PasswordBox and RichEditBox value, so no user or selected text is written.
    /// </summary>
    internal static class UiTextDump
    {
        private static readonly string[] SettingsPages =
            ["General", "Providers", "Actions", "FollowUp", "History", "Triggers", "TerminalComposer", "EmojiPicker", "Appearance", "Ignore", "About"];

        public static async Task<int> RunAsync(PopGuy.App app, DispatcherQueue dispatcher)
        {
            var total = 0;
            await Delay(dispatcher, 1500);
            if (app.ProbeOnboardingWindow?.Content is { } wizard) total += Dump("onboarding", wizard);
            foreach (var tag in SettingsPages)
            {
                app.ProbeShowSettingsSection(tag);
                await Delay(dispatcher, 600);
                if (app.ProbeSettingsWindow?.Content is { } content) total += Dump("settings:" + tag, content, skipItems: tag == "History");
            }
            if (app.ProbeToolbarContent() is { } toolbar) total += Dump("toolbar", toolbar);
            return total;
        }

        private static int Dump(string page, DependencyObject root, bool skipItems = false)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
            void Emit(string kind, object? value)
            {
                if (value is not string text) return;
                text = text.Trim();
                if (text.Length == 0 || text.All(c => c is >= '\uE000' and <= '\uF8FF')) return;
                if (!seen.Add(kind + "\0" + text)) return;
                Probes.Write("uitext", new() { ["page"] = page, ["kind"] = kind, ["text"] = text });
            }
            Walk(root, Emit, visited, skipItems);
            return seen.Count;
        }

        private static void Walk(DependencyObject node, Action<string, object?> emit, HashSet<DependencyObject> visited, bool skipItems)
        {
            if (!visited.Add(node)) return;
            if (skipItems && node is ItemsControl or ItemsRepeater) return;
            if (HoverTooltip.GetText(node) is { } tip) emit("tooltip", tip);
            switch (node)
            {
                // Header and placeholder only, and no descent: the value is drawn by inner text elements.
                case TextBox box:
                    emit("placeholder", box.PlaceholderText);
                    emit("header", box.Header);
                    return;
                case PasswordBox password:
                    emit("placeholder", password.PlaceholderText);
                    emit("header", password.Header);
                    return;
                case RichEditBox rich:
                    emit("placeholder", rich.PlaceholderText);
                    emit("header", rich.Header);
                    return;
                case TextBlock text:
                    emit("text", text.Text);
                    break;
                case SettingsCard card:
                    emit("header", card.Header);
                    emit("description", card.Description);
                    break;
                case SettingsExpander expander:
                    emit("header", expander.Header);
                    emit("description", expander.Description);
                    break;
                case ComboBox combo:
                    emit("header", combo.Header);
                    emit("placeholder", combo.PlaceholderText);
                    break;
                case ToggleSwitch toggle:
                    emit("header", toggle.Header);
                    emit("content", toggle.OnContent);
                    emit("content", toggle.OffContent);
                    break;
                case InfoBar bar:
                    emit("title", bar.Title);
                    emit("message", bar.Message);
                    break;
                case MenuFlyoutItemBase menu:
                    WalkMenuItem(menu, emit);
                    break;
            }
            if (node is ContentControl { Content: { } content })
            {
                emit("content", content);
                if (content is DependencyObject inner) Walk(inner, emit, visited, skipItems);
            }
            if (node is ItemsControl items)
                foreach (var item in items.Items) emit("item", item);
            if (node is UIElement element)
            {
                WalkFlyout(element.ContextFlyout, emit, visited, skipItems);
                WalkFlyout(FlyoutBase.GetAttachedFlyout((FrameworkElement)(object)element), emit, visited, skipItems);
            }
            switch (node)
            {
                case Button { Flyout: { } flyout }: WalkFlyout(flyout, emit, visited, skipItems); break;
                case SplitButton { Flyout: { } flyout }: WalkFlyout(flyout, emit, visited, skipItems); break;
            }
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(node, i), emit, visited, skipItems);
        }

        private static void WalkFlyout(FlyoutBase? flyout, Action<string, object?> emit, HashSet<DependencyObject> visited, bool skipItems)
        {
            switch (flyout)
            {
                case MenuFlyout menu:
                    foreach (var item in menu.Items) WalkMenuItem(item, emit);
                    break;
                case Flyout { Content: { } content }:
                    Walk(content, emit, visited, skipItems);
                    break;
            }
        }

        private static void WalkMenuItem(MenuFlyoutItemBase item, Action<string, object?> emit)
        {
            switch (item)
            {
                case MenuFlyoutSubItem sub:
                    emit("menu", sub.Text);
                    foreach (var child in sub.Items) WalkMenuItem(child, emit);
                    break;
                case MenuFlyoutItem entry:
                    emit("menu", entry.Text);
                    break;
            }
        }

        private static Task Delay(DispatcherQueue dispatcher, int milliseconds)
        {
            var done = new TaskCompletionSource();
            var timer = dispatcher.CreateTimer();
            timer.IsRepeating = false;
            timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            timer.Tick += (_, _) => done.TrySetResult();
            timer.Start();
            return done.Task;
        }
    }
}

namespace PopGuy
{
    /// <summary>The DEBUG harness's reach into the App's private state (the App is partial; no shared edit).</summary>
    public partial class App
    {
        internal Window? ProbeSettingsWindow => _settingsWindow;

        internal Window? ProbeOnboardingWindow => _onboardingWindow;

        internal void ProbeShowSettings() => ShowSettings();

        internal void ProbeShowSettingsSection(string tag) => ShowSettingsSection(tag, focusOcrSection: false);

        /// <summary>The toolbar window's content, read from the services' private field (they are not partial).</summary>
        internal UIElement? ProbeToolbarContent() =>
            typeof(PopGuy.Services.AppServices).GetField("_toolbar", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(_services) is Window { Content: UIElement content } ? content : null;
    }
}
#endif
