// ProviderAdoption.swift
// PopGuy — SettingsStore
//
// Points the actions still on an unconfigured provider at the one the user just
// set up, keeping each action's prompt, tone and other fields (GitHub issue #17;
// Windows: ProviderAdoption.cs and OnboardingActions.cs). Actions on a ready
// provider never move.
//
// Pure functions over value snapshots, so callers build the readiness snapshot
// off the main actor (Keychain, disk) and apply the result through the store.

import Foundation

// MARK: - ProviderReadiness

/// Which providers are set up, taken once when an adoption hook fires.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct ProviderReadiness: Sendable, Equatable {
    /// The key kinds with a key saved in the Keychain.
    var keyedKinds: Set<ProviderKind>
    /// The Custom (OpenAI-compatible) base URL.
    var customBaseURL: String
    /// The installed local (MLX) catalog ids, read from disk when the snapshot was taken.
    var installedLocalModelIDs: Set<String>

    /// Whether an action on `kind` and `model` can run: a key kind needs its key,
    /// Ollama a model, Custom an absolute http(s) base URL and a model, a local model
    /// its files (a model dedicated to one preset always counts as ready). A CLI
    /// always counts as ready: no default action starts on one, so the user put it there.
    func isReady(_ kind: ProviderKind, model: String?) -> Bool {
        let model = model ?? ""
        switch kind {
        case .ollama:
            return !model.trimmingCharacters(in: .whitespaces).isEmpty
        case .custom:
            return Self.isHTTPURL(customBaseURL) && !model.trimmingCharacters(in: .whitespaces).isEmpty
        case .mlxLocal:
            guard let local = ProviderAdoption.localModel(for: model) else { return false }
            return local.dedicatedPresetID != nil || installedLocalModelIDs.contains(local.id)
        case .claudeCLI, .codexCLI, .geminiCLI:
            return true
        case .openAI, .anthropic, .gemini, .glm, .openRouter, .deepL, .googleTranslate:
            return keyedKinds.contains(kind)
        }
    }

    private static func isHTTPURL(_ string: String) -> Bool {
        guard let url = URL(string: string.trimmingCharacters(in: .whitespaces)),
              let scheme = url.scheme?.lowercased(), url.host?.isEmpty == false
        else { return false }
        return scheme == "http" || scheme == "https"
    }
}

// MARK: - AdoptableActions

/// The actions adoption may re-point: the five built-in configs, the custom actions
/// and the Follow-up provider + model (nil kind = Follow-up follows Prompt).
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct AdoptableActions: Sendable, Equatable {
    var improve: ActionConfig
    var shorten: ActionConfig
    var proofread: ActionConfig
    var prompt: ActionConfig
    var translate: ActionConfig
    var customActions: [CustomAction]
    var followUpProviderKind: ProviderKind?
    var followUpModel: String?
}

// MARK: - ProviderAdoption

// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated enum ProviderAdoption {

    /// The kinds that run only with a saved key: the AI ones first, then the translation services.
    static let keyKinds: [ProviderKind] = [.openAI, .anthropic, .gemini, .glm, .openRouter, .deepL, .googleTranslate]

    /// The catalog model a local run of `id` loads: the local engine maps a catalog id
    /// to its repo id and passes any other value through, so a repo id resolves too.
    static func localModel(for id: String) -> LocalModel? {
        LocalModelCatalog.all.first { $0.id == id || $0.repoID == id }
    }

    /// True for a local model dedicated to one Library preset (the Humanizer): never an adoption target.
    static func isDedicatedLocalModel(_ id: String) -> Bool {
        localModel(for: id)?.dedicatedPresetID != nil
    }

    // MARK: Adopt

    /// Re-points every action that is not ready: Improve, Shorten, Proofread, Prompt and
    /// AI custom actions to an AI `newKind`; Translate and Translation custom actions to
    /// DeepL or Google Translate (keeping their model), or to an AI provider when they use
    /// a model; an explicit Follow-up provider to an AI provider (nil follows Prompt).
    /// Speak, Dictionary, Composer and the other custom types are never touched.
    /// Returns `actions` unchanged when nothing moves, or when `newKind` + `newModel`
    /// is a local model dedicated to one preset.
    ///
    /// - Parameter newModel: Key and CLI kinds: their default model; local: the installed
    ///   model; Ollama and Custom: the model just committed. Ignored for the translation services.
    static func adopt(
        _ actions: AdoptableActions, newKind: ProviderKind, newModel: String, readiness: ProviderReadiness
    ) -> AdoptableActions {
        if newKind == .mlxLocal, isDedicatedLocalModel(newModel) { return actions }
        let isAI = ActionKind.improve.allowedProviders.contains(newKind)

        func ai(_ kind: ProviderKind, _ model: String) -> (ProviderKind, String) {
            isAI && !readiness.isReady(kind, model: model) ? (newKind, newModel) : (kind, model)
        }
        func translation(_ kind: ProviderKind, _ model: String) -> (ProviderKind, String) {
            !readiness.isReady(kind, model: model) && (!newKind.usesModel || kind.usesModel)
                ? (newKind, newKind.usesModel ? newModel : model)
                : (kind, model)
        }
        func config(_ c: ActionConfig, _ rule: (ProviderKind, String) -> (ProviderKind, String)) -> ActionConfig {
            let (kind, model) = rule(c.providerKind, c.model)
            return kind == c.providerKind && model == c.model ? c : c.with(kind, model)
        }

        var result = actions
        result.improve = config(actions.improve, ai)
        result.shorten = config(actions.shorten, ai)
        result.proofread = config(actions.proofread, ai)
        result.prompt = config(actions.prompt, ai)
        result.translate = config(actions.translate, translation)
        result.customActions = actions.customActions.map { action in
            let (kind, model): (ProviderKind, String)
            switch action.type {
            case .ai:          (kind, model) = ai(action.providerKind, action.model)
            case .translation: (kind, model) = translation(action.providerKind, action.model)
            case .speech, .dictionary, .openURL, .runShortcut, .appleScript, .shellScript: return action
            }
            var moved = action
            moved.providerKind = kind
            moved.model = model
            return moved
        }
        if let kind = actions.followUpProviderKind, isAI,
           !readiness.isReady(kind, model: actions.followUpModel) {
            result.followUpProviderKind = newKind
            result.followUpModel = newModel
        }
        return result
    }

    // MARK: Launch pass

    /// The provider an existing install adopts once: Improve's provider and model when
    /// ready; else the first key kind with a saved key (AI kinds first) on its default
    /// model; else the first installed local model not dedicated to one preset, in
    /// catalog order. Never a CLI, Ollama or Custom unless Improve already uses it.
    /// Nil when nothing is set up.
    static func launchTarget(
        _ actions: AdoptableActions, readiness: ProviderReadiness
    ) -> (kind: ProviderKind, model: String)? {
        let improve = actions.improve
        if readiness.isReady(improve.providerKind, model: improve.model) {
            return (improve.providerKind, improve.model)
        }
        if let kind = keyKinds.first(where: readiness.keyedKinds.contains) {
            return (kind, kind.defaultModel ?? "")
        }
        let local = LocalModelCatalog.all.first {
            $0.dedicatedPresetID == nil && readiness.installedLocalModelIDs.contains($0.id)
        }
        return local.map { (.mlxLocal, $0.id) }
    }

    /// The one-time launch pass: adopts `launchTarget` when there is one, unless `done`
    /// (the stored flag) says it already ran.
    static func adoptOnLaunch(
        _ actions: AdoptableActions, done: Bool, readiness: ProviderReadiness
    ) -> AdoptableActions {
        guard !done, let target = launchTarget(actions, readiness: readiness) else { return actions }
        return adopt(actions, newKind: target.kind, newModel: target.model, readiness: readiness)
    }

    // MARK: Onboarding wizard

    /// The model a wizard commit uses: `verifiedModel` (the key verified on this step)
    /// when known; else, for a key saved earlier, the model Improve already has on
    /// `kind`, so a free-tier OpenRouter key stays on the free router (GitHub issue
    /// #19); else nil (the kind's default).
    static func wizardModel(_ actions: AdoptableActions, kind: ProviderKind, verifiedModel: String?) -> String? {
        if let verifiedModel { return verifiedModel }
        let improve = actions.improve
        return improve.providerKind == kind && !improve.model.isEmpty ? improve.model : nil
    }

    /// The wizard's explicit choice, so the last choice wins: an AI provider takes
    /// Improve, Shorten, Proofread, Prompt, and Translate when Translate uses a model,
    /// wherever they are; DeepL and Google Translate take Translate (keeping its model).
    /// Custom actions and an explicit Follow-up provider then follow only when not set up.
    /// A local model dedicated to one preset changes nothing.
    static func adoptWizardChoice(
        _ actions: AdoptableActions, kind: ProviderKind, model: String, readiness: ProviderReadiness
    ) -> AdoptableActions {
        if kind == .mlxLocal, isDedicatedLocalModel(model) { return actions }
        var chosen = actions
        if kind.usesModel {
            chosen.improve = actions.improve.with(kind, model)
            chosen.shorten = actions.shorten.with(kind, model)
            chosen.proofread = actions.proofread.with(kind, model)
            chosen.prompt = actions.prompt.with(kind, model)
            if actions.translate.providerKind.usesModel {
                chosen.translate = actions.translate.with(kind, model)
            }
        } else {
            chosen.translate = actions.translate.with(kind, kind.defaultModel ?? actions.translate.model)
        }
        return adopt(chosen, newKind: kind, newModel: model, readiness: readiness)
    }

    // MARK: Readiness snapshot

    /// Builds the readiness snapshot. Reads the Keychain once per key kind (presence
    /// only), so call it off the main actor and only when an adoption hook fires.
    static func readiness(
        keychain: KeychainManager, customBaseURL: String, installedLocalModelIDs: Set<String>
    ) -> ProviderReadiness {
        let keyed = keyKinds.filter { keychain.key(for: $0)?.isEmpty == false }
        return ProviderReadiness(
            keyedKinds: Set(keyed), customBaseURL: customBaseURL, installedLocalModelIDs: installedLocalModelIDs)
    }
}

// MARK: - ActionConfig re-pointing

private extension ActionConfig {
    /// This config on `kind` + `model`, keeping its prompt and tone.
    nonisolated func with(_ kind: ProviderKind, _ model: String) -> ActionConfig {
        ActionConfig(id: id, providerKind: kind, model: model, customPrompt: customPrompt, tone: tone)
    }
}
