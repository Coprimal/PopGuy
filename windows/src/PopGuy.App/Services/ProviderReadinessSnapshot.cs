using System.ComponentModel;
using PopGuy.Core.Actions;
using PopGuy.Core.Secrets;
using PopGuy.Core.Settings;
using PopGuy.LocalLLM;

namespace PopGuy.Services;

/// <summary>
/// The provider adoption hooks' shared steps (GitHub issue #17, <see cref="ProviderAdoption"/>): which providers are set
/// up, read off the UI thread from Credential Manager and the model folder (never an in-memory cache), then one write
/// through <see cref="SettingsStore.Update"/> applied to the settings it hands over, so a newer change is never replaced
/// by an old snapshot. A source that cannot be read refuses the adoption rather than guess. Logs counts only. Called on
/// the UI thread; the awaits come back to it.
/// </summary>
internal static class ProviderReadinessSnapshot
{
    /// <summary>The kinds that run only with a saved key (<see cref="ProviderAdoption.IsReady"/>).</summary>
    private static readonly ProviderKind[] KeyKinds =
    [
        ProviderKind.OpenAi, ProviderKind.Anthropic, ProviderKind.Gemini, ProviderKind.Glm, ProviderKind.OpenRouter,
        ProviderKind.DeepL, ProviderKind.GoogleTranslate,
    ];

    /// <summary>Whether a saved key of <paramref name="kind"/> makes it a target (the Settings key save).</summary>
    public static bool IsKeyKind(ProviderKind kind) => KeyKinds.Contains(kind);

    /// <summary>
    /// The actions not set up move to <paramref name="kind"/>'s <paramref name="model"/> (<see cref="ProviderAdoption.Adopt"/>),
    /// unless that provider is not set up itself.
    /// </summary>
    public static Task AdoptAsync(
        SettingsStore settings, ISecretStore secrets, ModelDownloader downloader, Action<string> log, string source,
        ProviderKind kind, string model) =>
        AdoptAsync(settings, secrets, downloader, log, source, kind, model, (s, r) => ProviderAdoption.Adopt(s, kind, model, r));

    /// <summary>As <see cref="AdoptAsync(SettingsStore, ISecretStore, ModelDownloader, Action{string}, string, ProviderKind, string)"/>, through <paramref name="change"/>.</summary>
    public static async Task AdoptAsync(
        SettingsStore settings, ISecretStore secrets, ModelDownloader downloader, Action<string> log, string source,
        ProviderKind kind, string model, Func<AppSettings, ProviderReadiness, AppSettings> change)
    {
        if (await TakeAsync(settings.Current, secrets, downloader, log) is not { } readiness) return;
        if (!ProviderAdoption.IsReady(readiness, kind, model)) return;
        Apply(settings, log, source, s => change(s, readiness with { CustomBaseUrl = s.CustomBaseUrl }));
    }

    /// <summary>
    /// The one-time launch pass (<see cref="ProviderAdoption.AdoptOnLaunch"/>); a snapshot that cannot be taken leaves
    /// the flag unset, so the next launch tries again.
    /// </summary>
    public static async Task AdoptOnLaunchAsync(
        SettingsStore settings, ISecretStore secrets, ModelDownloader downloader, Action<string> log)
    {
        if (await TakeAsync(settings.Current, secrets, downloader, log) is not { } readiness) return;
        Apply(settings, log, "launch", s => ProviderAdoption.AdoptOnLaunch(s, readiness with { CustomBaseUrl = s.CustomBaseUrl }));
    }

    /// <summary>
    /// The key kinds with a saved key and the installed catalog models, read on the thread pool; null when Credential
    /// Manager refused a read (logged with the Win32 code only).
    /// </summary>
    private static Task<ProviderReadiness?> TakeAsync(
        AppSettings current, ISecretStore secrets, ModelDownloader downloader, Action<string> log)
    {
        var defaultId = current.DefaultLocalModelId;
        var customBaseUrl = current.CustomBaseUrl;
        return Task.Run(() =>
        {
            HashSet<ProviderKind> keyed;
            try
            {
                keyed = [.. KeyKinds.Where(kind => secrets.Get(SecretIds.Provider(kind)) is not null)];
            }
            catch (Win32Exception e)
            {
                log($"provider adoption: credentials not read, error {e.NativeErrorCode}");
                return null;
            }
            // Read now, so the readiness predicate below never touches the disk (it runs inside the settings write).
            var installed = GgufCatalog.All.Where(downloader.IsDownloaded).Select(m => m.Id).ToHashSet();
            // Settings' default local model first (an action without a local model id runs it).
            var preferred = GgufCatalog.Resolve(null, defaultId).Id;
            return (ProviderReadiness?)new ProviderReadiness(
                keyed, customBaseUrl, id => installed.Contains(GgufCatalog.Resolve(id, defaultId).Id))
            {
                InstalledLocalModelIds = [.. installed.OrderBy(id => id == preferred ? 0 : 1)],
            };
        });
    }

    /// <summary>Writes <paramref name="change"/> when it changes anything; a failed write is logged. Never throws.</summary>
    private static void Apply(SettingsStore settings, Action<string> log, string source, Func<AppSettings, AppSettings> change)
    {
        var current = settings.Current;
        if (change(current) == current) return;
        AppSettings? before = null, after = null;
        try
        {
            settings.Update(s => after = change(before = s));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"provider adoption: {source} not saved, {e.GetType().Name}");
            return;
        }
        log($"provider adoption: {source}, {Moved(before!, after!)} actions moved");
    }

    /// <summary>How many actions changed provider or model between <paramref name="a"/> and <paramref name="b"/>.</summary>
    private static int Moved(AppSettings a, AppSettings b)
    {
        static bool Differs(ActionConfig x, ActionConfig y) => x.ProviderKind != y.ProviderKind || x.Model != y.Model;
        var builtins = new[]
        {
            Differs(a.ImproveConfig, b.ImproveConfig), Differs(a.ShortenConfig, b.ShortenConfig),
            Differs(a.ProofreadConfig, b.ProofreadConfig), Differs(a.PromptConfig, b.PromptConfig),
            Differs(a.TranslateConfig, b.TranslateConfig),
        }.Count(moved => moved);
        var customs = b.CustomActions.Count(x =>
            a.CustomActions.FirstOrDefault(y => y.Id == x.Id) is { } old && (old.ProviderKind != x.ProviderKind || old.Model != x.Model));
        var followUp = a.FollowUpProviderKind != b.FollowUpProviderKind || a.FollowUpModel != b.FollowUpModel ? 1 : 0;
        return builtins + customs + followUp;
    }
}
