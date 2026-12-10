// FollowUpSettingsView.swift
// PopGuy — UI/SettingsWindow
//
// The Settings → Follow-up page: the enable switch, what a typed message sends to
// the AI (last message or full conversation), the provider + model for typed
// instructions (the Prompt action's by default), and the action buttons of the
// Follow-up window (eligible actions only, at most `SettingsStore.followUpActionLimit`,
// reordered inline). No sheet: every control is inline.
//
// Isolation: @MainActor — implicitly via SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor.

import SwiftUI

struct FollowUpSettingsView: View {

    @ObservedObject var settings: SettingsStore
    let keychain: KeychainManager

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: SettingsMetrics.cardSpacing) {
                Text("Keep working on a result in its own window: type an instruction or run another action on the latest answer.")
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.horizontal, SettingsMetrics.cardPadding)
                generalGroup
                Group {
                    modelGroup
                    actionsGroup
                }
                .disabled(!settings.followUpEnabled)
            }
            .padding(SettingsMetrics.pagePadding)
        }
        .labeledContentStyle(.settingsRow)
    }

    // MARK: - General

    /// No title: the page header already reads "Follow-up" (the sidebar title).
    private var generalGroup: some View {
        SettingsGroup(nil) {
            LabeledContent {
                Toggle("Enable Follow-up", isOn: $settings.followUpEnabled)
                    .toggleStyle(CompactSwitch())
                    .labelsHidden()
            } label: {
                Text("Enable Follow-up")
                Text("Shows the Follow-up button on AI and translation results.")
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
            }

            SettingsDivider()

            LabeledContent {
                SettingsMenuPicker(
                    "Send to AI",
                    selection: $settings.followUpSendMode,
                    options: [
                        (FollowUpSendMode.lastMessage, "Last message only"),
                        (FollowUpSendMode.fullConversation, "Full conversation"),
                    ]
                )
            } label: {
                Text("Send to AI")
                Text("Full conversation sends the original text and every turn, so it uses more tokens and takes longer.")
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
            }
            .disabled(!settings.followUpEnabled)
        }
    }

    // MARK: - Provider and model

    private var promptConfig: ActionConfig { settings.config(for: .prompt) }

    /// True when a Follow-up provider is chosen (else the Prompt action's config is used).
    private var usesOwnModel: Binding<Bool> {
        Binding(
            get: { settings.followUpProviderKind != nil },
            set: { own in
                if own {
                    guard settings.followUpProviderKind == nil else { return }
                    let prompt = promptConfig
                    settings.followUpProviderKind = prompt.providerKind
                    settings.followUpModel = prompt.model
                } else {
                    settings.followUpProviderKind = nil
                    settings.followUpModel = nil
                }
            }
        )
    }

    private var providerBinding: Binding<ProviderKind> {
        Binding(
            get: { settings.followUpProviderKind ?? promptConfig.providerKind },
            set: { kind in
                guard kind != settings.followUpProviderKind else { return }
                settings.followUpProviderKind = kind
                settings.followUpModel = initialModel(for: kind)
            }
        )
    }

    private var modelBinding: Binding<String> {
        Binding(
            get: { settings.followUpModel ?? "" },
            set: { settings.followUpModel = $0 }
        )
    }

    /// The model picked when the provider changes: the Prompt action's model on
    /// its provider, else the first installed instruction model (local) or the
    /// first curated model; "" when there is none (the user types or picks one).
    private func initialModel(for kind: ProviderKind) -> String {
        let prompt = promptConfig
        if kind == prompt.providerKind { return prompt.model }
        if kind == .mlxLocal {
            return LocalModelCatalog
                .selectableModels(installed: settings.installedLocalModels, presetID: nil)
                .first { $0.completionPrompt == nil }?.id ?? ""
        }
        return kind.defaultModel ?? ""
    }

    private var modelGroup: some View {
        SettingsGroup("Model", description: "Used for the instructions you type in the Follow-up window. Action buttons use their own provider and model.") {
            LabeledContent {
                SettingsMenuPicker(
                    "Provider and model",
                    selection: usesOwnModel,
                    options: [(false, "Same as Prompt"), (true, "Custom")]
                )
            } label: {
                Text("Provider and model")
                Text(usesOwnModel.wrappedValue
                     ? "DeepL, Google Translate and completion-only local models can't follow instructions."
                     : "Prompt action: \(promptConfig.providerKind.displayName)"
                        + (promptConfig.model.isEmpty ? "" : " · \(promptConfig.model)"))
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
            }

            if usesOwnModel.wrappedValue {
                SettingsDivider()

                // The Actions page's provider + model fields, laid out as there.
                VStack(alignment: .leading, spacing: SettingsMetrics.contentSpacing) {
                    ProviderPicker(
                        label: "Provider",
                        selection: providerBinding,
                        allowed: ActionKind.prompt.allowedProviders
                    )
                    // Library preset nil: dedicated (completion-only) local models stay hidden.
                    ModelField(
                        label: "Model",
                        model: modelBinding,
                        providerKind: providerBinding.wrappedValue,
                        placeholder: "Model",
                        settings: settings,
                        keychain: keychain,
                        adoptsCommittedModel: true
                    )
                }
                .labeledContentStyle(.automatic)
            }

            if let status = modelStatus {
                SettingsDivider()
                HStack(alignment: .firstTextBaseline, spacing: 4) {
                    Image(systemName: "exclamationmark.triangle")
                        .font(.caption2)
                    Text(status)
                        .font(.settingsCaption)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .foregroundStyle(.orange)
            }
        }
    }

    /// A warning when typed instructions can't use the chosen model.
    private var modelStatus: String? {
        if settings.followUpConfig == nil {
            return "No model that follows instructions: the Follow-up window can't send typed messages. Choose a model here or for the Prompt action."
        }
        guard let kind = settings.followUpProviderKind else { return nil }
        let model = settings.followUpModel ?? ""
        if model.isEmpty {
            return "Choose a model. Until then, Follow-up uses the Prompt action's model."
        }
        if !SettingsStore.isInstructionCapable(providerKind: kind, model: model) {
            return "This model can't be used for instructions. Until you choose another, Follow-up uses the Prompt action's model."
        }
        return nil
    }

    // MARK: - Actions

    /// The chosen buttons, as the Follow-up window shows them.
    private var chosenIDs: [ActionIdentifier] { settings.effectiveFollowUpActionIDs }

    /// Actions that can be a Follow-up button and aren't chosen yet, in toolbar order.
    private var availableIDs: [ActionIdentifier] {
        let chosen = Set(chosenIDs)
        return settings.actionOrder.filter {
            FollowUpTranscript.isButtonEligible($0, customActions: settings.customActions) && !chosen.contains($0)
        }
    }

    private var limit: Int { SettingsStore.followUpActionLimit }

    private var actionsGroup: some View {
        SettingsGroup("Actions in the Follow-up window", description: "Buttons that run an action on the latest answer. AI and translation actions only.") {
            LabeledContent {
                HStack(spacing: 8) {
                    if settings.followUpActionIDs != nil {
                        Button("Reset") { settings.setFollowUpActionIDs(nil) }
                            .buttonStyle(RowTextButtonStyle(formRow: true))
                            .hoverTooltip("Use the first 3 actions of the toolbar")
                    }
                    addActionMenu
                }
            } label: {
                Text("\(chosenIDs.count) of \(limit)")
                Text("Up to \(limit) actions.")
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
            }

            ForEach(Array(chosenIDs.enumerated()), id: \.element) { index, id in
                SettingsDivider()
                chosenRow(id: id, index: index)
            }
        }
    }

    /// "Add action": a menu of the available actions; picking one appends it.
    /// Drawn like `SettingsMenuPicker`'s capsule (no selection to show).
    private var addActionMenu: some View {
        let available = availableIDs
        return Menu {
            ForEach(available, id: \.self) { id in
                Button(display(for: id).title) {
                    settings.setFollowUpActionIDs(chosenIDs + [id])
                }
            }
        } label: {
            SettingsInlineMenuLabel(title: "Add action")
        }
        .menuStyle(.button)
        .buttonStyle(BottomBarButtonStyle(height: 24, horizontalPadding: 12, menu: true))
        .menuIndicator(.hidden)
        .fixedSize()
        .disabled(chosenIDs.count >= limit || available.isEmpty)
    }

    private func chosenRow(id: ActionIdentifier, index: Int) -> some View {
        let item = display(for: id)
        return HStack(spacing: 10) {
            ActionIconView(icon: item.icon)
                .foregroundStyle(.secondary)
                .frame(width: 20)
            Text(item.title)
                .lineLimit(1)
            Spacer(minLength: 12)

            Button {
                move(from: index, by: -1)
            } label: {
                Image(systemName: "chevron.up")
            }
            .buttonStyle(RowIconButtonStyle())
            .disabled(index == 0)
            .hoverTooltip("Move up")

            Button {
                move(from: index, by: 1)
            } label: {
                Image(systemName: "chevron.down")
            }
            .buttonStyle(RowIconButtonStyle())
            .disabled(index == chosenIDs.count - 1)
            .hoverTooltip("Move down")

            Button {
                var ids = chosenIDs
                ids.remove(at: index)
                settings.setFollowUpActionIDs(ids)
            } label: {
                Image(systemName: "minus.circle")
            }
            .buttonStyle(RowIconButtonStyle())
            .hoverTooltip("Remove from the Follow-up window")
        }
    }

    private func move(from index: Int, by offset: Int) {
        var ids = chosenIDs
        let target = index + offset
        guard ids.indices.contains(index), ids.indices.contains(target) else { return }
        ids.swapAt(index, target)
        settings.setFollowUpActionIDs(ids)
    }

    /// Icon and title of an action, as the Follow-up window shows its button.
    private func display(for id: ActionIdentifier) -> (icon: ActionIcon, title: String) {
        switch id {
        case .builtin(.improve):   return (.sfSymbol("wand.and.stars"), "Improve")
        case .builtin(.shorten):   return (.sfSymbol("text.badge.minus"), "Shorten")
        case .builtin(.proofread): return (.sfSymbol("checkmark.bubble"), "Proofread")
        case .builtin(.translate): return (.sfSymbol("character.bubble"), "Translate")
        case .builtin(.prompt):    return (.sfSymbol("bubble.and.pencil"), "Prompt")
        case .speak:               return (.sfSymbol("speaker.wave.2"), "Speak")
        case .dictionary:          return (.sfSymbol("character.book.closed"), "Look up")
        case .custom(let uuid):
            guard let action = settings.customActions.first(where: { $0.id == uuid }) else {
                return (.sfSymbol("sparkles"), "Custom")
            }
            return (action.icon, action.title.isEmpty ? "(untitled)" : action.title)
        }
    }
}
