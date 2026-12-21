using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PopGuy.Controls;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.Settings;
using PopGuy.Services;
#if HAS_UNO
using PopGuy.Shims;
#endif
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PopGuy.Settings.Pages;

/// <summary>
/// Settings → About (macOS AboutView.swift, spec-3 §5.8). The version line is the informational version without the
/// +commit suffix, as the window's footer shows it; there is no build date (macOS PGReleaseDate): the SDK's
/// deterministic build leaves no build time in the assembly, and the exe's file time is whatever the copy or unzip gave
/// it. The Updates card shows <see cref="UpdateService"/>: the automatic checks switch
/// (<see cref="AppSettings.AutomaticallyChecksForUpdates"/>), Check for Updates… (disabled while a check runs or when
/// PopGuy is not installed) and the last result, with Update now once an update is ready. The links open through
/// HyperlinkButton's NavigateUri; Acknowledgements opens <c>Licenses\ThirdPartyNotices.txt</c> next to PopGuy.exe in the
/// default text editor. The Diagnostics cards (macOS AboutView's Diagnostics card) export the header and both logs to a
/// text file, show the log in File Explorer, and open a GitHub issue prefilled with the header
/// (<see cref="DiagnosticsSnapshot"/>, <see cref="DiagnosticsFormat"/>). The navigation parameter is the AppServices.
/// </summary>
public sealed partial class AboutPage : Page
{
    private AppServices? _services;
    private bool _subscribed;

    /// <summary>The switch is being set from the settings: its change event is not the user's.</summary>
    private bool _syncing;

    public AboutPage()
    {
        InitializeComponent();
        VersionText.Text = $"v{App.Version.Split('+')[0]}";
        AutoCheckToggle.Toggled += (_, _) => OnAutoCheckToggled();
        CheckButton.Click += (_, _) => _services?.Updates.CheckNow();
        UpdateNowButton.Click += (_, _) => _services?.Updates.ApplyAndRestart();
        AcknowledgementsButton.Click += (_, _) => OpenAcknowledgements();
        ExportLogsButton.Click += async (_, _) => await ExportLogsAsync();
        OpenLogFolderButton.Click += (_, _) => OpenLogFolder();
        ReportIssueButton.Click += async (_, _) => await ReportIssueAsync();
        HoverTooltip.SetText(CheckButton, "Check for a newer version of PopGuy");
        HoverTooltip.SetText(UpdateNowButton, "Restart PopGuy into the new version");
        HoverTooltip.SetText(ExportLogsButton, "Save the log and app details to a text file");
#if HAS_UNO
        HoverTooltip.SetText(OpenLogFolderButton, "Show the log file in your file manager");
#else
        HoverTooltip.SetText(OpenLogFolderButton, "Show the log file in File Explorer");
#endif
        HoverTooltip.SetText(ReportIssueButton, "Open a new GitHub issue with your app details filled in");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
#if HAS_UNO
        Loaded += (_, _) => LinuxUiText.Apply(this);
#endif
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _services = e.Parameter as AppServices;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_services is null) return;
        if (!_subscribed)
        {
            _services.Updates.Changed += Refresh;
            _services.Settings.Changed += OnSettingsChanged;
        }
        _subscribed = true;
        Refresh();
    }

    /// <summary>The window's first-show re-attach may raise Loaded before this Unloaded: a page still loaded keeps listening.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_services is null || IsLoaded) return;
        _services.Updates.Changed -= Refresh;
        _services.Settings.Changed -= OnSettingsChanged;
        _subscribed = false;
    }

    /// <summary>Queued: a change may be saved from any thread.</summary>
    private void OnSettingsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    private void Refresh()
    {
        if (_services is null) return;
        var updates = _services.Updates;
        _syncing = true;
        AutoCheckToggle.IsOn = _services.Settings.Current.AutomaticallyChecksForUpdates;
        _syncing = false;
        AutoCheckToggle.IsEnabled = updates.IsInstalled;
        CheckButton.IsEnabled = updates.CanCheck;
        UpdateNowButton.Visibility = updates.State == UpdateState.Ready ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusText.Text = updates.StatusText ?? "";
        UpdateStatusText.Style = (Style)Resources[updates.State == UpdateState.Ready ? "AccentStatusStyle" : "CaptionStyle"];
    }

    /// <summary>The notices file in the default app for .txt; a failure (no file, no handler) is logged.</summary>
    private void OpenAcknowledgements()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Licenses", "ThirdPartyNotices.txt");
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _services?.Log.Write($"about: acknowledgements not opened, {e.GetType().Name}");
        }
    }

    // Diagnostics.

    /// <summary>The export header from the current settings; the saved-key presence is read off the UI thread.</summary>
    private static async Task<SystemInfo> SystemInfoAsync(AppServices services)
    {
        var settings = services.Settings.Current;
        var keyed = await DiagnosticsSnapshot.KeyedProvidersAsync(services.Credentials, services.Log.Write);
        return DiagnosticsSnapshot.Make(settings, keyed);
    }

    /// <summary>
    /// Export Logs…: the header and both logs to a .txt file the user picks (macOS default name). Reading the logs and
    /// writing the file run off the UI thread; a failure shows the macOS alert, never the error's message.
    /// </summary>
    private async Task ExportLogsAsync()
    {
        if (_services is not { } services) return;
        var generated = DateTimeOffset.Now;
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"PopGuy-diagnostics-{generated.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}",
        };
        picker.FileTypeChoices.Add("Text", new List<string> { ".txt" });
        if (!Own(picker)) return;
        ExportLogsButton.IsEnabled = false;
        try
        {
            var file = await picker.PickSaveFileAsync();
            if (file?.Path is not { Length: > 0 } path) return;
            var info = await SystemInfoAsync(services);
            var saved = await Task.Run(() =>
            {
                var (current, old) = services.Log.ReadContents();
                var report = DiagnosticsFormat.Report(info, current, old, generated);
                try
                {
                    File.WriteAllText(path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    services.Log.Write($"about: diagnostics export failed, {DiagnosticsFormat.ErrorSummary(e)}");
                    return false;
                }
            });
            if (!saved) await AlertAsync("Export Failed", "Could not save the diagnostics file.");
        }
        catch (COMException e)
        {
            // A picker or dialog Windows refused to show.
            services.Log.Write($"about: diagnostics export picker failed, {DiagnosticsFormat.ErrorSummary(e)}");
            try
            {
                await AlertAsync("Export Failed", "Could not save the diagnostics file.");
            }
            catch (COMException alert)
            {
                // Another dialog is already open: the failure is logged above.
                services.Log.Write($"about: export alert not shown, {DiagnosticsFormat.ErrorSummary(alert)}");
            }
        }
        finally
        {
            ExportLogsButton.IsEnabled = true;
        }
    }

    /// <summary>The picker belongs to the Settings window (an unpackaged app's pickers need an owner window).</summary>
    private bool Own(object picker)
    {
        if (XamlRoot?.ContentIslandEnvironment is not { } environment) return false;
        InitializeWithWindow.Initialize(picker, Win32Interop.GetWindowFromWindowId(environment.AppWindowId));
        return true;
    }

    /// <summary>
    /// File Explorer with popguy.log selected, or the log folder when no log was written yet (macOS: Finder). A failure
    /// is logged with its summary only.
    /// </summary>
    private void OpenLogFolder()
    {
        if (_services is not { } services) return;
        var log = services.Log;
        try
        {
#if HAS_UNO
            // The log folder in the default file manager (a file manager cannot be told to select a file portably).
            var open = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            open.ArgumentList.Add(EnsuredFolder(log.FolderPath));
            Process.Start(open)?.Dispose();
#else
            // One raw argument string: Explorer parses /select, itself and mishandles a quoted whole token.
            var arguments = File.Exists(log.CurrentLogPath)
                ? $"/select,\"{log.CurrentLogPath}\""
                : $"\"{EnsuredFolder(log.FolderPath)}\"";
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, arguments) { UseShellExecute = false })?.Dispose();
#endif
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            services.Log.Write($"about: log folder not opened, {DiagnosticsFormat.ErrorSummary(e)}");
        }
    }

    private static string EnsuredFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Report an Issue: a GitHub new-issue page prefilled with the header, never log lines.</summary>
    private async Task ReportIssueAsync()
    {
        if (_services is not { } services) return;
        var info = await SystemInfoAsync(services);
        var url = DiagnosticsFormat.IssueUrl(info, DateTimeOffset.Now);
        try
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(url))
                services.Log.Write("about: issue page not opened");
        }
        catch (COMException e)
        {
            services.Log.Write($"about: issue page not opened, {DiagnosticsFormat.ErrorSummary(e)}");
        }
    }

    private async Task AlertAsync(string title, string message)
    {
        if (XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        ThemeApplier.Apply(dialog, this);
        await dialog.ShowAsync();
    }

    private void OnAutoCheckToggled()
    {
        if (_syncing || _services is null) return;
        var on = AutoCheckToggle.IsOn;
        try
        {
            _services.Settings.Update(s => s with { AutomaticallyChecksForUpdates = on });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _services.Log.Write($"settings: automaticallyChecksForUpdates not saved, {e.GetType().Name}");
            Refresh();
        }
    }
}
