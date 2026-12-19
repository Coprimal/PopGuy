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
using PopGuy.Linux.Core.Session;
using PopGuy.Platform.Output;
using PopGuy.Platform.Session;
using PopGuy.Platform.Capture;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;
using DPoint = System.Drawing.Point;
using DRect = System.Drawing.Rectangle;
using DSize = System.Drawing.Size;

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
            if (args.Contains("--selftest-toolbar"))
            {
                // The wizard of a fresh profile would take the focus the probe measures.
                MarkOnboarded();
                dispatcher.TryEnqueue(DispatcherQueuePriority.Low, async () =>
                {
                    try
                    {
                        await ToolbarProbe.RunAsync((PopGuy.App)Application.Current, dispatcher);
                        Environment.ExitCode = 0;
                    }
                    catch (Exception e)
                    {
                        Write("toolbar", new() { ["event"] = "failed", ["error"] = e.GetType().Name, ["where"] = e.StackTrace?.Split((char)10).FirstOrDefault()?.Trim(), ["message"] = e.Message });
                        Environment.ExitCode = 1;
                    }
                    exit();
                });
                return;
            }
            if (args.Contains("--probe-paste"))
            {
                // The wizard of a fresh profile would take the focus of the target app the probe pastes into.
                MarkOnboarded();
                dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => _ = Task.Run(() =>
                {
                    try
                    {
                        PasteProbe.Run(args);
                        Environment.ExitCode = 0;
                    }
                    catch (Exception e)
                    {
                        Write("paste", new() { ["event"] = "failed", ["error"] = e.GetType().Name });
                        Environment.ExitCode = 1;
                    }
                    dispatcher.TryEnqueue(() => exit());
                }));
                return;
            }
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
    /// <c>--probe-paste &lt;label&gt; [--payload text|html|png|uri] [--repeat N]</c>: waits 3 s (the QA script focuses the
    /// target app meanwhile), preloads the clipboard with the payload, pastes a fixed text into the focused window through
    /// <see cref="PasteBack"/>, and logs to <c>paste</c>: target exe name, chord, result, whether the clipboard came back
    /// and the fingerprints (SHA-256 over the sorted target:sha256(data) list) before and after. Never the text or contents.
    /// </summary>
    internal static class PasteProbe
    {
        private const int FocusWaitMs = 3000;
        private const int PauseMs = 2000;
        private const int AfterSettleMs = 300;
        private const string Pasted = "PG-PASTE-OK";

        public static void Run(string[] args)
        {
            var at = Array.IndexOf(args, "--probe-paste");
            var label = at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : "paste";
            var payload = ValueOf(args, "--payload") ?? "text";
            var repeat = int.TryParse(ValueOf(args, "--repeat"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 1;
            Thread.Sleep(FocusWaitMs);
            for (var i = 0; i < repeat; i++)
            {
                if (i > 0) Thread.Sleep(PauseMs);
                RunOnce(label, payload, i);
            }
        }

        private static string? ValueOf(string[] args, string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static void RunOnce(string label, string payload, int run)
        {
            var record = new Dictionary<string, object?> { ["event"] = "paste", ["label"] = label, ["payload"] = payload, ["run"] = run };
            if (!Preload(payload, run))
            {
                record["result"] = "preloadFailed";
                Probes.Write("paste", record);
                return;
            }
            Thread.Sleep(200);
            var target = ForegroundApp.Snapshot();
            record["target"] = target.Exe;
            record["chord"] = PasteProbeSupport.ChordName(target.Hwnd);
            record["targetsBeforeHash"] = ClipboardFingerprint.Compute();
            var watch = Stopwatch.StartNew();
            var result = PasteBack.PasteAsync(Pasted, target).GetAwaiter().GetResult();
            record["restoreMs"] = watch.ElapsedMilliseconds;
            record["result"] = $"{result.Status}:{result.Reason}";
            record["restore"] = result.ClipboardRestore?.ToString();
            record["restored"] = result.ClipboardRestore is ClipboardRestoreResult.Restored or ClipboardRestoreResult.Unchanged;
            Thread.Sleep(AfterSettleMs);
            record["targetsAfterHash"] = ClipboardFingerprint.Compute();
            Probes.Write("paste", record);
        }

        private static bool Preload(string payload, int run)
        {
            var plain = Encoding.UTF8.GetBytes($"popguy-paste-probe-{run}");
            return payload switch
            {
                "html" => PasteProbeSupport.Preload(
                [
                    ("text/html", Encoding.UTF8.GetBytes($"<b>popguy-paste-probe-{run}</b>")),
                    ("UTF8_STRING", plain),
                ]),
                "png" => PasteProbeSupport.Preload([("image/png", MakePng())]),
                "uri" => PasteProbeSupport.Preload(
                [
                    ("text/uri-list", Encoding.UTF8.GetBytes("file:///tmp/popguy-probe.txt\r\n")),
                ]),
                _ => ClipboardGuard.WriteText($"popguy-paste-probe-{run}", excludeFromHistory: false),
            };
        }

        /// <summary>A 64x64 RGB noise PNG (about 12 KB), built in memory.</summary>
        private static byte[] MakePng()
        {
            const int Size = 64;
            var raw = new byte[Size * (1 + Size * 3)];
            var seed = 12345u;
            for (var y = 0; y < Size; y++)
            {
                var row = y * (1 + Size * 3);
                for (var x = 0; x < Size * 3; x++)
                {
                    seed = seed * 1664525u + 1013904223u;
                    raw[row + 1 + x] = (byte)(seed >> 24);
                }
            }
            using var data = new MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(data, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(raw);
            }
            using var png = new MemoryStream();
            png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            var header = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, Size);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Size);
            header[8] = 8;
            header[9] = 2;
            Chunk(png, "IHDR", header);
            Chunk(png, "IDAT", data.ToArray());
            Chunk(png, "IEND", []);
            return png.ToArray();
        }

        private static void Chunk(Stream stream, string type, byte[] body)
        {
            var length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
            stream.Write(length);
            var typed = Encoding.ASCII.GetBytes(type).Concat(body).ToArray();
            stream.Write(typed);
            var crc = 0xFFFFFFFFu;
            foreach (var b in typed)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            var tail = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tail, ~crc);
            stream.Write(tail);
        }
    }

    /// <summary>
    /// <c>--selftest-toolbar</c>: the toolbar window's placement, focus and tooltip popup, to the <c>toolbar</c> probe log
    /// (never the selected text, a key or a URL). X11: 20 show / hand-back cycles, one line each and a summary line.
    /// Wayland (no pointer or foreign activation yet): one cycle, placement and tooltip bounds only.
    /// </summary>
    internal static class ToolbarProbe
    {
        private const int Cycles = 20;
        private const int SettleMs = 300;
        private const int HandBackTimeoutMs = 1000;

        public static async Task RunAsync(PopGuy.App app, DispatcherQueue dispatcher)
        {
            var session = LinuxSession.Kind;
            var x11 = session == SessionKind.X11;
            var cycles = x11 ? Cycles : 1;
            var popup = new TooltipPopup();
            double errMax = 0;
            long handedBackMax = 0;
            var taken = 0;

            // The toolbar App.OnLaunched showed for the self-test is the first cycle's start: hide it, let the focus settle.
            await Delay(dispatcher, 800);
            app.ProbeToolbarWindow()?.Hide();
            await Delay(dispatcher, SettleMs);

            for (var i = 0; i < cycles; i++)
            {
                var record = new Dictionary<string, object?> { ["event"] = "cycle", ["cycle"] = i, ["session"] = session.ToString() };
                var source = ForegroundApp.Snapshot();
                var focusBefore = x11 ? ToolbarWindowStyle.ForegroundWindow() : 0;
                var pointer = ToolbarWindowStyle.CursorPosition();
                app.ProbeShowCanned(source);
                await Delay(dispatcher, SettleMs);

                var window = app.ProbeToolbarWindow();
                if (window is null)
                {
                    record["error"] = "noToolbarWindow";
                    Probes.Write("toolbar", record);
                    break;
                }
                var rect = ToolbarWindowStyle.WindowRect(window.Hwnd);
                var expected = ExpectedOrigin(rect.Size, pointer);
                // Without a pointer (Wayland before the shell backend) the placement sits at the screen corner, where the
                // window manager clamps into the work area: check containment there instead of the exact origin.
                var err = Math.Max(Math.Abs(rect.X - expected.X), Math.Abs(rect.Y - expected.Y));
                if (!x11)
                {
                    var wa = MonitorInfo.WorkArea(rect.Location);
                    err = wa.IsEmpty ? err : Math.Max(Math.Max(0, wa.Left - rect.Left), Math.Max(Math.Max(0, wa.Top - rect.Top),
                        Math.Max(Math.Max(0, rect.Right - wa.Right), Math.Max(0, rect.Bottom - wa.Bottom))));
                }
                errMax = Math.Max(errMax, err);
                record["xid"] = (long)X11Windows.Real(window.Hwnd);
                record["pointer"] = Point(pointer);
                record["window"] = Rect(rect);
                record["sourcePid"] = source.ProcessId; record["sourceExe"] = source.Exe; record["sourceOwn"] = source.IsOwnProcess;
                record["expected"] = Point(expected);
                record["errPx"] = err;

                if (x11)
                {
                    var focusAfter = ToolbarWindowStyle.ForegroundWindow();
                    var took = ToolbarWindowStyle.IsToolbarOrOwnedForeground(window.Hwnd);
                    record["focusBefore"] = (long)focusBefore;
                    record["focusAfter"] = (long)focusAfter;
                    record["activation"] = took ? "taken" : "never";
                    long? handedBackMs = null;
                    if (took)
                    {
                        taken++;
                        var watch = Stopwatch.StartNew();
                        ToolbarWindowStyle.HandBackForeground(window.Hwnd, source.Hwnd);
                        while (source.Hwnd != 0 && ToolbarWindowStyle.ForegroundWindow() != source.Hwnd && watch.ElapsedMilliseconds < HandBackTimeoutMs)
                            await Delay(dispatcher, 5);
                        handedBackMs = watch.ElapsedMilliseconds;
                        handedBackMax = Math.Max(handedBackMax, handedBackMs.Value);
                    }
                    record["handedBackMs"] = handedBackMs;
                }
                else
                {
                    record["focusBefore"] = null;
                    record["focusAfter"] = null;
                    record["activation"] = null;
                    record["handedBackMs"] = null;
                }

                record["tooltipBounds"] = await popup.ShowAsync(app, window, rect, dispatcher);
                Probes.Write("toolbar", record);
                popup.Hide();
                window.Hide();
                await Delay(dispatcher, 100);
            }

            popup.Close();
            Probes.Write("toolbar", new()
            {
                ["event"] = "summary", ["session"] = session.ToString(), ["cycles"] = cycles, ["errPxMax"] = errMax,
                ["activationTaken"] = x11 ? taken : null, ["handedBackMsMax"] = x11 ? handedBackMax : null,
            });
        }

        /// <summary>The origin the shared placement gives a canned toolbar of <paramref name="size"/> at <paramref name="pointer"/> (grew-downward unknown).</summary>
        private static DPoint ExpectedOrigin(DSize size, DPoint pointer)
        {
            var work = MonitorInfo.WorkArea(pointer);
            if (work.IsEmpty) work = new DRect(0, 0, 1280, 800);
            return PanelPositioning.PanelOrigin(size, new DRect(pointer, DSize.Empty), work, pointer, null);
        }

        private static Dictionary<string, object?> Point(DPoint p) => new() { ["x"] = p.X, ["y"] = p.Y };

        internal static Dictionary<string, object?> Rect(DRect r) =>
            new() { ["x"] = r.X, ["y"] = r.Y, ["w"] = r.Width, ["h"] = r.Height };

        internal static Task Delay(DispatcherQueue dispatcher, int milliseconds)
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

    /// <summary>
    /// One reused tooltip window shown through <see cref="PopupWindows"/> (the popup path the hover tooltip uses): created
    /// once, styled and registered as owned by the toolbar, placed next to a toolbar button.
    /// </summary>
    internal sealed class TooltipPopup
    {
        private Window? _window;
        private nint _xid;
        private nint _owner;

        public async Task<Dictionary<string, object?>> ShowAsync(PopGuy.App app, PopGuy.Toolbar.ToolbarWindow toolbar, DRect toolbarRect, DispatcherQueue dispatcher)
        {
            var result = new Dictionary<string, object?>();
            try
            {
                var scale = MonitorInfo.Scale(new DPoint(toolbarRect.X, toolbarRect.Y));
                var size = new DSize((int)Math.Round(180 * scale), (int)Math.Round(32 * scale));
                if (_window is null)
                {
                    _window = new Window
                    {
                        Content = new Border { Child = new TextBlock { Text = "Tooltip probe", Margin = new Thickness(8) } },
                    };
                    _window.AppWindow.Show(false);
                    await ToolbarProbe.Delay(dispatcher, 300);
                    PopGuy.Shims.X11Wiring.Register(_window.AppWindow, _window);
                    _xid = PopGuy.Shims.X11Wiring.Resolve(_window.AppWindow.Id);
                }
                else
                {
                    PopupWindows.Show(_xid);
                }
                if (_xid == 0)
                {
                    result["error"] = "noPopupXid";
                    return result;
                }
                if (_owner != toolbar.Hwnd)
                {
                    PopupWindows.Prepare(toolbar.Hwnd, _xid);
                    _owner = toolbar.Hwnd;
                }

                var anchor = ButtonAnchor(app, toolbarRect, scale);
                var assumed = X11Windows.FrameExtents(_xid);
                var bounds = PopupWindows.Place(_xid, anchor, size);
                await ToolbarProbe.Delay(dispatcher, 150);
                var settled = PopupWindows.Settle(_xid, anchor, size, bounds, assumed);
                if (settled.Replaced) await ToolbarProbe.Delay(dispatcher, 100);
                var actual = ToolbarWindowStyle.WindowRect(_xid);
                result["actualSize"] = new { w = settled.Client.Width, h = settled.Client.Height, frameExtents = new { l = settled.Extents.Left, r = settled.Extents.Right, t = settled.Extents.Top, b = settled.Extents.Bottom }, replaced = settled.Replaced };
                var onScreen = !actual.IsEmpty && MonitorInfo.Monitors().Any(m => m.Contains(actual));
                result["x"] = actual.X;
                result["y"] = actual.Y;
                result["w"] = actual.Width;
                result["h"] = actual.Height;
                result["requested"] = ToolbarProbe.Rect(bounds);
                result["onScreen"] = onScreen;
                result["outsideToolbar"] = !actual.IsEmpty && !actual.IntersectsWith(toolbarRect);
            }
            catch (Exception e)
            {
                result["error"] = e.GetType().Name;
                result["message"] = e.Message;
            }
            return result;
        }

        public void Hide()
        {
            if (_xid != 0) PopupWindows.Hide(_xid);
        }

        public void Close()
        {
            if (_xid == 0) return;
            PopupWindows.Close(_xid);
            _window?.Close();
            _window = null;
            _xid = 0;
        }

        /// <summary>
        /// The first visible button's horizontal span, over the toolbar's full height, so the tooltip lands below or above
        /// the whole toolbar and not over its own button. The toolbar's rect when no button is found.
        /// </summary>
        private static DRect ButtonAnchor(PopGuy.App app, DRect toolbarRect, double scale)
        {
            if (app.ProbeToolbarContent() is not { } content || FindButton(content) is not { } button) return toolbarRect;
            var left = button.TransformToVisual(content).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var x = toolbarRect.X + (int)Math.Round(left * scale);
            var width = Math.Max(1, (int)Math.Round(button.ActualWidth * scale));
            return new DRect(Math.Clamp(x, toolbarRect.Left, Math.Max(toolbarRect.Left, toolbarRect.Right - 1)), toolbarRect.Y, width, toolbarRect.Height);
        }

        private static Button? FindButton(DependencyObject node)
        {
            if (node is Button { Visibility: Visibility.Visible, ActualWidth: > 0 } button) return button;
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                if (FindButton(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
            return null;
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

        /// <summary>The toolbar window, read from the services' private field (they are not partial).</summary>
        internal PopGuy.Toolbar.ToolbarWindow? ProbeToolbarWindow() =>
            typeof(PopGuy.Services.AppServices).GetField("_toolbar", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(_services) as PopGuy.Toolbar.ToolbarWindow;

        /// <summary>Shows the canned self-test toolbar for <paramref name="source"/> (what <c>--selftest-toolbar</c> shows at launch).</summary>
        internal void ProbeShowCanned(ForegroundApp source) => _services?.ShowCannedToolbar(PopGuy.Debug.Probes.SelfTestText, source);

        internal void ProbeShowSettingsSection(string tag) => ShowSettingsSection(tag, focusOcrSection: false);

        /// <summary>The toolbar window's content, read from the services' private field (they are not partial).</summary>
        internal UIElement? ProbeToolbarContent() =>
            typeof(PopGuy.Services.AppServices).GetField("_toolbar", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(_services) is Window { Content: UIElement content } ? content : null;
    }
}
#endif
