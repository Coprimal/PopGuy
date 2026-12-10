using PopGuy.Core.Actions;

namespace PopGuy.Core.Settings;

/// <summary>
/// Where the wizard points the actions (macOS pointAIActionsAtLocalModel and pointActionsAtCloudProvider): the user's
/// explicit choice takes the built-ins wherever they are, so the last choice wins; custom actions and an explicit
/// Follow-up provider follow only when not set up (<see cref="ProviderAdoption.Adopt"/>). Each action keeps its custom
/// prompt and tone; a change is saved only when it differs. Unlike macOS, an AI provider also takes Translate when
/// Translate uses a model; a translation service (DeepL, Google Translate) keeps it.
/// </summary>
public static class OnboardingActions
{
    /// <summary>
    /// Improve, Shorten, Proofread, Prompt and Translate on <paramref name="kind"/>'s <paramref name="model"/>; Translate
    /// stays on DeepL or Google Translate. The other actions not set up follow.
    /// </summary>
    public static AppSettings WithAiActionsOn(AppSettings s, ProviderKind kind, string model, ProviderReadiness readiness) =>
        ProviderAdoption.Adopt(BuiltinsOn(s, kind, model), kind, model, readiness);

    /// <summary>
    /// A verified cloud key: an AI provider takes the built-ins (<see cref="WithAiActionsOn"/>) with its default model;
    /// DeepL and Google Translate take Translate (keeping its model, they use none). The other actions not set up follow.
    /// </summary>
    public static AppSettings WithCloudProvider(AppSettings s, ProviderKind kind, ProviderReadiness readiness) => kind switch
    {
        ProviderKind.DeepL or ProviderKind.GoogleTranslate => ProviderAdoption.Adopt(
            s with
            {
                TranslateConfig = s.TranslateConfig with
                {
                    ProviderKind = kind,
                    Model = kind.DefaultModel() ?? s.TranslateConfig.Model,
                },
            },
            kind, kind.DefaultModel() ?? "", readiness),
        _ => WithAiActionsOn(s, kind, kind.DefaultModel() ?? "", readiness),
    };

    /// <summary>The built-ins on <paramref name="kind"/>'s <paramref name="model"/>, Translate only when it uses a model.</summary>
    private static AppSettings BuiltinsOn(AppSettings s, ProviderKind kind, string model) => s with
    {
        ImproveConfig = s.ImproveConfig with { ProviderKind = kind, Model = model },
        ShortenConfig = s.ShortenConfig with { ProviderKind = kind, Model = model },
        ProofreadConfig = s.ProofreadConfig with { ProviderKind = kind, Model = model },
        PromptConfig = s.PromptConfig with { ProviderKind = kind, Model = model },
        TranslateConfig = s.TranslateConfig.ProviderKind.UsesModel()
            ? s.TranslateConfig with { ProviderKind = kind, Model = model }
            : s.TranslateConfig,
    };

    /// <summary>Saves <paramref name="change"/> when it changes anything; a failed write is logged.</summary>
    public static void Save(SettingsStore settings, Action<string> log, Func<AppSettings, AppSettings> change)
    {
        var current = settings.Current;
        if (change(current) == current) return;
        try
        {
            settings.Update(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"settings: onboarding actions not saved, {e.GetType().Name}");
        }
    }
}
