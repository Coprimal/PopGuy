using PopGuy.Core.Actions;
using PopGuy.Core.Settings;
using PopGuy.LocalLLM;

namespace PopGuy.Tests.Core;

// Contract: where the wizard points the built-in actions (macOS pointAIActionsAtLocalModel, pointActionsAtCloudProvider),
// and provider adoption (GitHub issue #17): only actions on an unconfigured provider move to the one just set up.
public sealed class OnboardingActionsTests
{
    /// <summary>The keyed kinds given, no Custom base URL, and the catalog's default model installed.</summary>
    private static ProviderReadiness Readiness(params ProviderKind[] keyed) => new(
        keyed.ToHashSet(), "", id => GgufCatalog.Resolve(id).Id == GgufCatalog.Default.Id)
    {
        InstalledLocalModelIds = [GgufCatalog.Default.Id],
    };

    private static CustomAction Custom(string title, CustomActionType type, ProviderKind kind, string model) => new()
    {
        Title = title, SystemPrompt = "Do it.", Type = type, ProviderKind = kind, Model = model,
    };

    [Fact]
    public void AnAiKeyTakesEveryBuiltinAndKeepsTheirPrompts()
    {
        var before = new AppSettings
        {
            ImproveConfig = ActionConfig.Default(ActionKind.Improve) with { CustomPrompt = "Keep it short.", Tone = TranslateTone.Formal },
        };

        var after = OnboardingActions.WithCloudProvider(before, ProviderKind.Anthropic, Readiness(ProviderKind.Anthropic));

        var model = ProviderKind.Anthropic.DefaultModel()!;
        Assert.Equal("claude-sonnet-5-5", model);
        Assert.All(
            new[] { after.ImproveConfig, after.ShortenConfig, after.ProofreadConfig, after.PromptConfig, after.TranslateConfig },
            c => Assert.Equal((ProviderKind.Anthropic, model), (c.ProviderKind, c.Model)));
        Assert.Equal("Keep it short.", after.ImproveConfig.CustomPrompt);
        Assert.Equal(TranslateTone.Formal, after.ImproveConfig.Tone);
    }

    [Fact]
    public void AFreeTierOpenRouterKeyPutsTheBuiltinsOnTheFreeRouter()
    {
        var after = OnboardingActions.WithCloudProvider(
            new AppSettings(), ProviderKind.OpenRouter, Readiness(ProviderKind.OpenRouter), ProviderKindExtensions.OpenRouterFreeModel);

        Assert.All(
            new[] { after.ImproveConfig, after.ShortenConfig, after.ProofreadConfig, after.PromptConfig },
            c => Assert.Equal((ProviderKind.OpenRouter, "openrouter/free"), (c.ProviderKind, c.Model)));
    }

    [Fact]
    public void ASavedKeyCommitKeepsTheModelTheBuiltinsHaveOnThatProvider()
    {
        // Leaving the step again with no verified tier keeps a free-tier OpenRouter key on the free router (issue #19).
        var before = new AppSettings
        {
            ImproveConfig = ActionConfig.Default(ActionKind.Improve) with { ProviderKind = ProviderKind.OpenRouter, Model = "openrouter/free" },
        };

        var after = OnboardingActions.WithCloudProvider(before, ProviderKind.OpenRouter, Readiness(ProviderKind.OpenRouter));

        Assert.All(
            new[] { after.ImproveConfig, after.ShortenConfig, after.ProofreadConfig, after.PromptConfig },
            c => Assert.Equal((ProviderKind.OpenRouter, "openrouter/free"), (c.ProviderKind, c.Model)));
    }

    [Fact]
    public void AnAiProviderLeavesTranslateOnATranslationService()
    {
        var before = new AppSettings
        {
            TranslateConfig = ActionConfig.Default(ActionKind.Translate) with { ProviderKind = ProviderKind.DeepL },
        };

        var after = OnboardingActions.WithAiActionsOn(before, ProviderKind.MlxLocal, "gguf-qwen3.5-4b", Readiness());

        Assert.Equal(before.TranslateConfig, after.TranslateConfig);
        Assert.Equal((ProviderKind.MlxLocal, "gguf-qwen3.5-4b"), (after.ImproveConfig.ProviderKind, after.ImproveConfig.Model));
    }

    [Fact]
    public void ATranslationKeyTakesTranslateOnly()
    {
        var before = new AppSettings();

        var after = OnboardingActions.WithCloudProvider(before, ProviderKind.DeepL, Readiness(ProviderKind.DeepL));

        Assert.Equal(ProviderKind.DeepL, after.TranslateConfig.ProviderKind);
        Assert.Equal(before.TranslateConfig.Model, after.TranslateConfig.Model);
        Assert.Equal(before.ImproveConfig, after.ImproveConfig);
    }

    [Fact]
    public void TheWizardChoiceTakesTheBuiltinsEvenFromAReadyProvider()
    {
        var keyless = Custom("Keyless", CustomActionType.Ai, ProviderKind.OpenAi, "gpt-6.1-terra");
        var onCli = Custom("CLI", CustomActionType.Ai, ProviderKind.ClaudeCli, "sonnet");
        var local = GgufCatalog.Default.Id;
        var before = new AppSettings
        {
            ImproveConfig = ActionConfig.Default(ActionKind.Improve) with { ProviderKind = ProviderKind.MlxLocal, Model = local },
            ShortenConfig = ActionConfig.Default(ActionKind.Shorten) with { ProviderKind = ProviderKind.MlxLocal, Model = local },
            ProofreadConfig = ActionConfig.Default(ActionKind.Proofread) with { ProviderKind = ProviderKind.MlxLocal, Model = local },
            PromptConfig = ActionConfig.Default(ActionKind.Prompt) with { ProviderKind = ProviderKind.MlxLocal, Model = local },
            TranslateConfig = ActionConfig.Default(ActionKind.Translate) with { ProviderKind = ProviderKind.DeepL },
            CustomActions = [keyless, onCli],
        };

        var after = OnboardingActions.WithCloudProvider(before, ProviderKind.Anthropic, Readiness(ProviderKind.Anthropic, ProviderKind.DeepL));

        // The last wizard choice wins for the built-ins, though the local model is installed; Translate stays on DeepL.
        Assert.All(
            new[] { after.ImproveConfig, after.ShortenConfig, after.ProofreadConfig, after.PromptConfig },
            c => Assert.Equal((ProviderKind.Anthropic, "claude-sonnet-5-5"), (c.ProviderKind, c.Model)));
        Assert.Equal(before.TranslateConfig, after.TranslateConfig);
        // Custom actions follow only when not set up.
        Assert.Equal([keyless with { ProviderKind = ProviderKind.Anthropic, Model = "claude-sonnet-5-5" }, onCli], after.CustomActions);
    }

    [Fact]
    public void OnlyUnconfiguredActionsMove()
    {
        var keyless = Custom("Keyless", CustomActionType.Ai, ProviderKind.OpenAi, "gpt-6.1-terra");
        var onCli = Custom("CLI", CustomActionType.Ai, ProviderKind.ClaudeCli, "sonnet");
        var onLocal = Custom("Local", CustomActionType.Ai, ProviderKind.MlxLocal, GgufCatalog.Default.Id);
        var speech = Custom("Speech", CustomActionType.Speech, ProviderKind.OpenAi, "gpt-6.1-terra");
        var before = new AppSettings
        {
            ShortenConfig = ActionConfig.Default(ActionKind.Shorten) with { ProviderKind = ProviderKind.Anthropic, Model = "claude-opus-5" },
            ProofreadConfig = ActionConfig.Default(ActionKind.Proofread) with { ProviderKind = ProviderKind.MlxLocal, Model = "" },
            PromptConfig = ActionConfig.Default(ActionKind.Prompt) with { ProviderKind = ProviderKind.MlxLocal, Model = "qwen3.5-4b" },
            TranslateConfig = ActionConfig.Default(ActionKind.Translate) with { ProviderKind = ProviderKind.DeepL },
            CustomActions = [keyless, onCli, onLocal, speech],
            FollowUpProviderKind = ProviderKind.OpenAi,
            FollowUpModel = "gpt-6.1-terra",
        };
        var readiness = Readiness(ProviderKind.Anthropic, ProviderKind.DeepL, ProviderKind.Gemini);

        var after = ProviderAdoption.Adopt(before, ProviderKind.Gemini, "gemini-4-argon", readiness);

        // Moved: the built-in, the AI custom action and the explicit Follow-up on keyless OpenAI.
        Assert.Equal((ProviderKind.Gemini, "gemini-4-argon"), (after.ImproveConfig.ProviderKind, after.ImproveConfig.Model));
        Assert.Equal(keyless with { ProviderKind = ProviderKind.Gemini, Model = "gemini-4-argon" }, after.CustomActions[0]);
        Assert.Equal((ProviderKind.Gemini, "gemini-4-argon"), (after.FollowUpProviderKind, after.FollowUpModel));
        // Stayed: keyed Anthropic, the installed local model (an empty or macOS-twin id runs it too), a CLI, keyed
        // DeepL, and a Speech action.
        Assert.Equal(before.ShortenConfig, after.ShortenConfig);
        Assert.Equal(before.ProofreadConfig, after.ProofreadConfig);
        Assert.Equal(before.PromptConfig, after.PromptConfig);
        Assert.Equal(before.TranslateConfig, after.TranslateConfig);
        Assert.Equal([onCli, onLocal, speech], after.CustomActions.Skip(1));
        // Nothing left to move: the same instance, so Save writes nothing.
        Assert.Same(after, ProviderAdoption.Adopt(after, ProviderKind.Gemini, "gemini-4-argon", readiness));
    }

    [Fact]
    public void LaunchPassAdoptsTheSavedProviderOnce()
    {
        var before = new AppSettings();
        var readiness = Readiness(ProviderKind.Anthropic);

        var after = ProviderAdoption.AdoptOnLaunch(before, readiness);

        Assert.Equal((ProviderKind.Anthropic, "claude-sonnet-5-5"), (after.ImproveConfig.ProviderKind, after.ImproveConfig.Model));
        Assert.True(after.ProviderAdoptionDone);
        // The second launch: the flag is set, so nothing changes, even with another provider set up since.
        var reset = after with { ImproveConfig = before.ImproveConfig };
        Assert.Same(reset, ProviderAdoption.AdoptOnLaunch(reset, Readiness(ProviderKind.Anthropic, ProviderKind.Gemini)));
    }
}
