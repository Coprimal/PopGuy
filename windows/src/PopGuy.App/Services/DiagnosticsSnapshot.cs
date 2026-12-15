using System.Globalization;
using System.Runtime.InteropServices;
using PopGuy.Core.Actions;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.Secrets;
using PopGuy.Core.Settings;

namespace PopGuy.Services;

/// <summary>
/// Collects the <see cref="SystemInfo"/> header of a diagnostics export from the running app (macOS
/// DiagnosticsSnapshot.swift): app and Windows versions, elevation, the built-in actions' providers, and which providers
/// have a saved key. Reads names, versions and counts only: never key values, the Custom provider base URL, custom
/// action titles or any user text.
/// </summary>
internal static class DiagnosticsSnapshot
{
    /// <summary>The version without the <c>+commit</c> suffix, as About shows it.</summary>
    public static string AppVersion => App.Version.Split('+')[0];

    /// <summary>
    /// The build: the first 12 characters of the informational version's <c>+commit</c> suffix (Windows has no build
    /// number like macOS CFBundleVersion), or <c>unknown</c>.
    /// </summary>
    public static string Build
    {
        get
        {
            var plus = App.Version.IndexOf('+');
            if (plus < 0 || plus == App.Version.Length - 1) return "unknown";
            var commit = App.Version[(plus + 1)..];
            return commit.Length > 12 ? commit[..12] : commit;
        }
    }

    /// <summary>"Windows 11 10.0.26100" (build 22000 and later is Windows 11).</summary>
    public static string PlatformLine
    {
        get
        {
            var version = Environment.OSVersion.Version;
            var name = version.Build >= 22000 ? "Windows 11" : "Windows 10";
            return string.Create(CultureInfo.InvariantCulture, $"{name} {version.Major}.{version.Minor}.{version.Build}");
        }
    }

    /// <summary>The architecture this process runs as, e.g. "Arm64" or "X64" (an x64 build under emulation says X64).</summary>
    public static string ProcessArch => RuntimeInformation.ProcessArchitecture.ToString();

    /// <summary>Whether PopGuy runs elevated (as administrator).</summary>
    public static bool IsElevated => Environment.IsPrivilegedProcess;

    /// <summary>The launch log line (macOS: <c>app: launch v&lt;version&gt; (&lt;build&gt;), macOS …, &lt;arch&gt;, accessibility …</c>).</summary>
    public static string LaunchLine() =>
        $"app: launch v{AppVersion} ({Build}), {PlatformLine}, {ProcessArch}, elevated {(IsElevated ? "yes" : "no")}";

    /// <summary>Builds the header from <paramref name="settings"/> and the providers with a saved key. Cheap.</summary>
    public static SystemInfo Make(AppSettings settings, IReadOnlyList<ProviderKind> keyedProviders) => new()
    {
        AppVersion = AppVersion,
        Build = Build,
        PlatformLine = PlatformLine,
        Arch = ProcessArch,
        Locale = CultureInfo.CurrentUICulture.Name,
        PermissionsLine = $"Elevated: {(IsElevated ? "yes" : "no")}",
        Actions =
        [
            Line("Improve", settings.ImproveConfig, settings.ImproveEnabled),
            Line("Shorten", settings.ShortenConfig, settings.ShortenEnabled),
            Line("Proofread", settings.ProofreadConfig, settings.ProofreadEnabled),
            Line("Translate", settings.TranslateConfig, settings.TranslateEnabled),
            Line("Prompt", settings.PromptConfig, settings.PromptEnabled),
        ],
        FollowUpProvider = settings.FollowUpProviderKind?.DisplayName(),
        KeyedProviders = [.. keyedProviders.Select(kind => kind.DisplayName()).Order(StringComparer.Ordinal)],
        CustomActionCount = settings.CustomActions.Count,
    };

    /// <summary>
    /// The key providers with a non-empty saved key (presence only), read on the thread pool. Any failure reading a
    /// provider's key is logged with its error summary only, and that provider counts as having no key, so the Report
    /// and Export handlers never fault here.
    /// </summary>
    public static Task<IReadOnlyList<ProviderKind>> KeyedProvidersAsync(ISecretStore secrets, Action<string> log) =>
        Task.Run<IReadOnlyList<ProviderKind>>(() =>
        {
            var keyed = new List<ProviderKind>();
            foreach (var kind in Enum.GetValues<ProviderKind>().Where(ProviderReadinessSnapshot.IsKeyKind))
            {
                try
                {
                    if (!string.IsNullOrEmpty(secrets.Get(SecretIds.Provider(kind)))) keyed.Add(kind);
                }
                catch (Exception e)
                {
                    log($"diagnostics: credentials not read for {kind}, {DiagnosticsFormat.ErrorSummary(e)}");
                }
            }
            return keyed;
        });

    private static SystemInfo.ActionLine Line(string name, ActionConfig config, bool enabled) =>
        new(name, config.ProviderKind.DisplayName(), config.Model, enabled);
}
