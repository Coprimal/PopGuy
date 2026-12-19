using Microsoft.UI.Dispatching;
using PopGuy.Core.Settings;

namespace PopGuy.Services;

/// <summary>Where an update check stands.</summary>
internal enum UpdateState { Idle, Checking, Downloading, Ready, UpToDate, Failed }

// Linux twin of windows/src/PopGuy.App/Services/UpdateService.cs (Velopack: Windows-only). Same public API.
// LINUX-STUB: 17.4 (the AppImage updater and the .deb notice replace this file's body).
internal sealed class UpdateService : IDisposable
{
    public UpdateService(SettingsStore settings, DispatcherQueue dispatcher, Action<string> log)
    {
    }

    /// <summary>The state, the pending version or the last result changed. UI thread.</summary>
#pragma warning disable CS0067 // Raised by the real updater (17.4).
    public event Action? Changed;

    /// <summary>Update now: PopGuy is to quit, so the updater can replace it. UI thread.</summary>
    public event Action? ExitRequested;
#pragma warning restore CS0067

    public bool IsInstalled => false;

    public UpdateState State => UpdateState.Idle;

    public string? PendingVersion => null;

    public bool CanCheck => false;

    public string? StatusText => "Updates come with the installed version of PopGuy.";

    public void Start()
    {
    }

    public void CheckNow()
    {
    }

    public void ApplyAndRestart()
    {
    }

    public void Dispose()
    {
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
