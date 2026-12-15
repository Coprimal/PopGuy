// ProviderAdoptionTests.swift
// PopGuyTests
//
// Contract (GitHub issue #17): only actions on an unconfigured provider move to
// the one just set up; the launch pass runs once; a model dedicated to one preset
// is never a target; the wizard's explicit choice takes the built-ins.
// Mirrors windows/tests/PopGuy.Tests/Core/OnboardingActionsTests.cs.

import Foundation
import Testing
@testable import PopGuy

@MainActor
struct ProviderAdoptionTests {

    private static let gemma = "gemma-4-e2b"
    private static let humanizer = "humanizer-12b"

    private static func config(_ id: ActionKind, _ kind: ProviderKind, _ model: String) -> ActionConfig {
        ActionConfig(id: id, providerKind: kind, model: model)
    }

    /// Every action on the default keyless OpenAI model, no custom actions, Follow-up following Prompt.
    private static func defaults() -> AdoptableActions {
        AdoptableActions(
            improve: .defaultImprove,
            shorten: .defaultShorten,
            proofread: .defaultProofread,
            prompt: .defaultPrompt,
            translate: .defaultTranslate,
            customActions: [],
            followUpProviderKind: nil,
            followUpModel: nil
        )
    }

    private static func readiness(_ keyed: Set<ProviderKind> = [], installed: Set<String> = []) -> ProviderReadiness {
        ProviderReadiness(keyedKinds: keyed, customBaseURL: "", installedLocalModelIDs: installed)
    }

    private static func custom(
        _ title: String, _ type: CustomActionType, _ kind: ProviderKind, _ model: String, preset: String? = nil
    ) -> CustomAction {
        CustomAction(title: title, type: type, systemPrompt: "Do it.", providerKind: kind, model: model,
                     libraryPresetID: preset)
    }

    @Test("only unconfigured actions move")
    func onlyUnconfiguredActionsMove() {
        let keyless = Self.custom("Keyless", .ai, .openAI, "gpt-6.1-terra")
        let onCLI = Self.custom("CLI", .ai, .claudeCLI, "sonnet")
        let humanize = Self.custom("Humanize", .ai, .mlxLocal, Self.humanizer, preset: "ai.humanize")
        let speech = Self.custom("Speech", .speech, .openAI, "gpt-6.1-terra")
        let notInstalled = Self.custom("Not installed", .ai, .mlxLocal, "qwen3.5-4b")
        let gemmaRepo = LocalModelCatalog.model(for: Self.gemma)!.repoID
        var before = Self.defaults()
        before.improve = ActionConfig(id: .improve, providerKind: .openAI, model: "gpt-6.1-terra",
                                      customPrompt: "Keep it short.", tone: .formal)
        before.shorten = Self.config(.shorten, .anthropic, "claude-opus-5")
        before.proofread = Self.config(.proofread, .mlxLocal, Self.gemma)
        before.prompt = Self.config(.prompt, .mlxLocal, gemmaRepo)
        before.translate = Self.config(.translate, .deepL, "gpt-6.1-terra")
        before.customActions = [keyless, onCLI, humanize, speech, notInstalled]
        before.followUpProviderKind = .openAI
        before.followUpModel = "gpt-6.1-terra"
        let readiness = Self.readiness([.anthropic, .deepL, .gemini], installed: [Self.gemma, Self.humanizer])

        let after = ProviderAdoption.adopt(before, newKind: .gemini, newModel: "gemini-4-argon", readiness: readiness)

        // Moved, keeping prompt and tone: the built-in, the AI custom actions on keyless OpenAI and on a local model
        // not installed, and the explicit Follow-up on keyless OpenAI.
        #expect(after.improve == ActionConfig(id: .improve, providerKind: .gemini, model: "gemini-4-argon",
                                              customPrompt: "Keep it short.", tone: .formal))
        var movedKeyless = keyless
        movedKeyless.providerKind = .gemini
        movedKeyless.model = "gemini-4-argon"
        var movedNotInstalled = notInstalled
        movedNotInstalled.providerKind = .gemini
        movedNotInstalled.model = "gemini-4-argon"
        #expect(after.customActions == [movedKeyless, onCLI, humanize, speech, movedNotInstalled])
        #expect(after.followUpProviderKind == .gemini && after.followUpModel == "gemini-4-argon")
        // Stayed: keyed Anthropic, the installed local model (also by its repo id), keyed DeepL.
        #expect(after.shorten == before.shorten)
        #expect(after.proofread == before.proofread)
        #expect(after.prompt == before.prompt)
        #expect(after.translate == before.translate)
        // Nothing left to move.
        #expect(ProviderAdoption.adopt(after, newKind: .gemini, newModel: "gemini-4-argon", readiness: readiness) == after)
    }

    @Test("an AI key leaves Translate on DeepL")
    func anAIKeyLeavesTranslateOnDeepL() {
        var onDeepL = Self.defaults()
        onDeepL.translate = Self.config(.translate, .deepL, "gpt-6.1-terra")
        let readiness = Self.readiness([.anthropic])

        let kept = ProviderAdoption.adopt(onDeepL, newKind: .anthropic, newModel: "claude-sonnet-5-5", readiness: readiness)
        #expect(kept.translate == onDeepL.translate)

        // Counter-case: a Translate on keyless OpenAI uses a model, so the AI provider takes it.
        let moved = ProviderAdoption.adopt(Self.defaults(), newKind: .anthropic, newModel: "claude-sonnet-5-5",
                                           readiness: readiness)
        #expect(moved.translate == Self.config(.translate, .anthropic, "claude-sonnet-5-5"))
    }

    @Test("launch pass adopts the saved provider once")
    func launchPassAdoptsTheSavedProviderOnce() {
        let before = Self.defaults()

        let after = ProviderAdoption.adoptOnLaunch(before, done: false, readiness: Self.readiness([.anthropic]))

        #expect(after.improve == Self.config(.improve, .anthropic, "claude-sonnet-5-5"))
        #expect(after.shorten == Self.config(.shorten, .anthropic, "claude-sonnet-5-5"))
        // The flag is set: nothing changes, even with another provider set up since.
        #expect(ProviderAdoption.adoptOnLaunch(before, done: true, readiness: Self.readiness([.gemini])) == before)
        // Nothing set up: nothing changes.
        #expect(ProviderAdoption.adoptOnLaunch(before, done: false, readiness: Self.readiness()) == before)
    }

    @Test("a dedicated-preset model is never a target")
    func aDedicatedPresetModelIsNeverATarget() {
        let before = Self.defaults()

        #expect(ProviderAdoption.launchTarget(before, readiness: Self.readiness(installed: [Self.humanizer])) == nil)
        let target = ProviderAdoption.launchTarget(before, readiness: Self.readiness(installed: [Self.humanizer, Self.gemma]))
        #expect(target?.kind == .mlxLocal && target?.model == Self.gemma)
        #expect(ProviderAdoption.adopt(before, newKind: .mlxLocal, newModel: Self.humanizer,
                                       readiness: Self.readiness(installed: [Self.humanizer])) == before)
    }

    @Test("wizard choice takes the built-ins even from a ready provider")
    func wizardChoiceTakesTheBuiltinsEvenFromAReadyProvider() {
        let keyless = Self.custom("Keyless", .ai, .openAI, "gpt-6.1-terra")
        let onCLI = Self.custom("CLI", .ai, .claudeCLI, "sonnet")
        var before = Self.defaults()
        before.improve = Self.config(.improve, .mlxLocal, Self.gemma)
        before.shorten = Self.config(.shorten, .mlxLocal, Self.gemma)
        before.proofread = Self.config(.proofread, .mlxLocal, Self.gemma)
        before.prompt = Self.config(.prompt, .mlxLocal, Self.gemma)
        before.translate = Self.config(.translate, .deepL, "gpt-6.1-terra")
        before.customActions = [keyless, onCLI]

        let after = ProviderAdoption.adoptWizardChoice(
            before, kind: .anthropic, model: "claude-sonnet-5-5",
            readiness: Self.readiness([.anthropic, .deepL], installed: [Self.gemma]))

        // The last wizard choice wins for the built-ins, though the local model is installed; Translate stays on DeepL.
        #expect(after.improve == Self.config(.improve, .anthropic, "claude-sonnet-5-5"))
        #expect(after.shorten == Self.config(.shorten, .anthropic, "claude-sonnet-5-5"))
        #expect(after.proofread == Self.config(.proofread, .anthropic, "claude-sonnet-5-5"))
        #expect(after.prompt == Self.config(.prompt, .anthropic, "claude-sonnet-5-5"))
        #expect(after.translate == before.translate)
        // Custom actions follow only when not set up.
        var movedKeyless = keyless
        movedKeyless.providerKind = .anthropic
        movedKeyless.model = "claude-sonnet-5-5"
        #expect(after.customActions == [movedKeyless, onCLI])
    }

    /// A saved key committed again (leaving the step, re-choosing Cloud) with no
    /// verified tier keeps the model the built-ins already have on that provider,
    /// so a free-tier OpenRouter key stays on the free router (GitHub issue #19).
    @Test("saved-key wizard model: verified model, else Improve's model on the same kind, else nil")
    func savedKeyWizardModel() {
        var onFree = Self.defaults()
        onFree.improve = Self.config(.improve, .openRouter, "openrouter/free")

        #expect(ProviderAdoption.wizardModel(onFree, kind: .openRouter, verifiedModel: nil) == "openrouter/free")
        #expect(ProviderAdoption.wizardModel(onFree, kind: .openRouter, verifiedModel: "x/y") == "x/y")
        #expect(ProviderAdoption.wizardModel(onFree, kind: .anthropic, verifiedModel: nil) == nil)
        #expect(ProviderAdoption.wizardModel(Self.defaults(), kind: .openRouter, verifiedModel: nil) == nil)
    }
}
