using PopGuy.Core.Actions;

namespace PopGuy.Core.Settings;

/// <summary>
/// Which providers are set up, taken once off the UI thread (GitHub issue #17). Core cannot see the local model files,
/// so the App injects <paramref name="LocalModelReady"/>: whether the model a local run of that id would load is
/// installed (an empty, unknown or macOS-twin id resolves to the default local model, as at run time).
/// </summary>
/// <param name="KeyedKinds">The key kinds with a key saved in Credential Manager.</param>
/// <param name="CustomBaseUrl">The Custom (OpenAI-compatible) base URL.</param>
public sealed record ProviderReadiness(
    IReadOnlySet<ProviderKind> KeyedKinds, string CustomBaseUrl, Func<string?, bool> LocalModelReady)
{
    /// <summary>
    /// The installed local model ids that may be a launch-pass target, preferred first (the App puts Settings' default
    /// local model first). A model dedicated to one preset never belongs here; Windows has none today.
    /// </summary>
    public IReadOnlyList<string> InstalledLocalModelIds { get; init; } = [];
}

/// <summary>
/// Points the actions still on an unconfigured provider at the one the user just set up, keeping each action's prompt,
/// tone and other fields (GitHub issue #17; macOS <c>ProviderAdoption.swift</c>). Actions on a ready provider never move.
/// </summary>
public static class ProviderAdoption
{
    /// <summary>The kinds that run only with a saved key: the AI ones first, then the translation services.</summary>
    private static readonly ProviderKind[] KeyKinds =
    [
        ProviderKind.OpenAi, ProviderKind.Anthropic, ProviderKind.Gemini, ProviderKind.Glm, ProviderKind.OpenRouter,
        ProviderKind.DeepL, ProviderKind.GoogleTranslate,
    ];

    /// <summary>
    /// Whether an action on <paramref name="kind"/> and <paramref name="model"/> can run: a key kind needs its key,
    /// Ollama a model, Custom an absolute http(s) base URL and a model, a local model its file; a CLI always counts as
    /// ready (no default action starts on one, so the user put it there).
    /// </summary>
    public static bool IsReady(ProviderReadiness readiness, ProviderKind kind, string? model) => kind switch
    {
        ProviderKind.Ollama => !string.IsNullOrWhiteSpace(model),
        ProviderKind.Custom => IsHttpUrl(readiness.CustomBaseUrl) && !string.IsNullOrWhiteSpace(model),
        ProviderKind.MlxLocal => readiness.LocalModelReady(model),
        ProviderKind.ClaudeCli or ProviderKind.CodexCli or ProviderKind.GeminiCli => true,
        _ => readiness.KeyedKinds.Contains(kind),
    };

    /// <summary>
    /// Re-points every action that is not ready: Improve, Shorten, Proofread, Prompt and AI custom actions to an AI
    /// <paramref name="newKind"/>; Translate and Translation custom actions to DeepL or Google Translate (keeping their
    /// model), or to an AI provider when they use a model; an explicit Follow-up provider to an AI provider (null follows
    /// Prompt). Speak, Look up, Composer and the other custom types are never touched. Returns
    /// <paramref name="s"/> itself when nothing changes.
    /// </summary>
    /// <param name="newModel">The model the AI actions take (key and CLI kinds: their default model; local: the installed
    /// model; Ollama and Custom: the model just committed). Ignored for the translation services.</param>
    public static AppSettings Adopt(AppSettings s, ProviderKind newKind, string newModel, ProviderReadiness readiness)
    {
        (ProviderKind, string) Ai(ProviderKind kind, string model) =>
            newKind.UsesModel() && !IsReady(readiness, kind, model) ? (newKind, newModel) : (kind, model);

        (ProviderKind, string) Translation(ProviderKind kind, string model) =>
            !IsReady(readiness, kind, model) && (!newKind.UsesModel() || kind.UsesModel())
                ? (newKind, newKind.UsesModel() ? newModel : model)
                : (kind, model);

        ActionConfig Config(ActionConfig c, Func<ProviderKind, string, (ProviderKind, string)> rule)
        {
            var (kind, model) = rule(c.ProviderKind, c.Model);
            return c with { ProviderKind = kind, Model = model };
        }

        CustomAction Custom(CustomAction a)
        {
            var rule = a.Type switch
            {
                CustomActionType.Ai => Ai,
                CustomActionType.Translation => Translation,
                _ => (Func<ProviderKind, string, (ProviderKind, string)>?)null,
            };
            if (rule is null) return a;
            var (kind, model) = rule(a.ProviderKind, a.Model);
            return kind == a.ProviderKind && model == a.Model ? a : a with { ProviderKind = kind, Model = model };
        }

        var customs = s.CustomActions.Select(Custom).ToList();
        var followUp = s.FollowUpProviderKind is { } fk && newKind.UsesModel() && !IsReady(readiness, fk, s.FollowUpModel)
            ? (Kind: (ProviderKind?)newKind, Model: (string?)newModel)
            : (Kind: s.FollowUpProviderKind, Model: s.FollowUpModel);

        var adopted = s with
        {
            ImproveConfig = Config(s.ImproveConfig, Ai),
            ShortenConfig = Config(s.ShortenConfig, Ai),
            ProofreadConfig = Config(s.ProofreadConfig, Ai),
            PromptConfig = Config(s.PromptConfig, Ai),
            TranslateConfig = Config(s.TranslateConfig, Translation),
            CustomActions = customs.SequenceEqual(s.CustomActions, ReferenceEqualityComparer.Instance) ? s.CustomActions : customs,
            FollowUpProviderKind = followUp.Kind,
            FollowUpModel = followUp.Model,
        };
        return adopted == s ? s : adopted;
    }

    /// <summary>
    /// The provider an existing install adopts on its first launch with this version: Improve's provider and model when
    /// ready; else the first key kind with a saved key (AI kinds first) on its default model; else the first installed
    /// local model. Never a CLI, Ollama or Custom unless Improve already uses it. Null when nothing is set up.
    /// </summary>
    public static (ProviderKind Kind, string Model)? LaunchTarget(AppSettings s, ProviderReadiness readiness)
    {
        var improve = s.ImproveConfig;
        if (IsReady(readiness, improve.ProviderKind, improve.Model))
            return (improve.ProviderKind, improve.Model);
        foreach (var kind in KeyKinds)
            if (readiness.KeyedKinds.Contains(kind))
                return (kind, kind.DefaultModel() ?? "");
        return readiness.InstalledLocalModelIds.Count > 0 ? (ProviderKind.MlxLocal, readiness.InstalledLocalModelIds[0]) : null;
    }

    /// <summary>
    /// The one-time launch pass (<see cref="AppSettings.ProviderAdoptionDone"/>): adopts <see cref="LaunchTarget"/> when
    /// there is one and sets the flag either way. Returns <paramref name="s"/> itself once the flag is set.
    /// </summary>
    public static AppSettings AdoptOnLaunch(AppSettings s, ProviderReadiness readiness)
    {
        if (s.ProviderAdoptionDone) return s;
        var adopted = LaunchTarget(s, readiness) is { } target ? Adopt(s, target.Kind, target.Model, readiness) : s;
        return adopted with { ProviderAdoptionDone = true };
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
