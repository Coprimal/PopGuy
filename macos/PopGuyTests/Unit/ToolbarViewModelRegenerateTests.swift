// ToolbarViewModelRegenerateTests.swift
// PopGuyTests
//
// Tests for Regenerate on ToolbarViewModel: which results can be regenerated
// and what regenerate() re-dispatches.

import ApplicationServices
import Foundation
import Testing
@testable import PopGuy

// MARK: - Recording spy

@MainActor
private final class RecordingActionHandler: ToolbarActionHandling {
    @MainActor enum Call: Equatable {
        case improve(String)
        case shorten(String)
        case proofread(String)
        case translate(String, TargetLanguage)
        case custom(UUID, String)
        case prompt(String, String)
    }

    private(set) var calls: [Call] = []

    func improve(text: String, viewModel: ToolbarViewModel) { calls.append(.improve(text)) }
    func shorten(text: String, viewModel: ToolbarViewModel) { calls.append(.shorten(text)) }
    func proofread(text: String, viewModel: ToolbarViewModel) { calls.append(.proofread(text)) }
    func translate(text: String, targetLanguage: TargetLanguage, viewModel: ToolbarViewModel) {
        calls.append(.translate(text, targetLanguage))
    }
    func custom(action: CustomAction, text: String, viewModel: ToolbarViewModel) {
        calls.append(.custom(action.id, text))
    }
    func dictionary(text: String, targetLanguage: TargetLanguage, viewModel: ToolbarViewModel) {}
    func dictionary(text: String, config: DictionaryConfig, actionName: String, viewModel: ToolbarViewModel) {}
    func recordSpeak(text: String, engineLabel: String, accent: String, sourceBundleID: String?) {}
    func recordScriptAction(actionName: String, typeLabel: String, input: String, output: String, success: Bool, errorMessage: String?, startedAt: Date, sourceBundleID: String?) {}
    func prompt(promptText: String, text: String, viewModel: ToolbarViewModel) {
        calls.append(.prompt(promptText, text))
    }
    func cancel() {}
}

@MainActor
private final class StubScriptRunner: ScriptActionRunning {
    func run(_ action: CustomAction, text: String, fullText: String) async throws -> ScriptActionResult {
        ScriptActionResult(text: "script output")
    }
}

// MARK: - Helpers

@MainActor
private func makeVM(text: String = "a b c d") -> (ToolbarViewModel, RecordingActionHandler) {
    let vm = ToolbarViewModel()
    let handler = RecordingActionHandler()
    vm.actionHandler = handler
    let ref = SourceElementRef(element: AXUIElementCreateSystemWide())
    vm.update(text: text, sourceElement: ref, screenRect: nil, sourceBundleID: nil)
    return (vm, handler)
}

// MARK: - Regenerate

@Suite("ToolbarViewModel regenerate")
@MainActor
struct ToolbarViewModelRegenerateTests {

    @Test("regenerate after Improve calls improve again with the original text")
    func regenerateImprove() {
        let (vm, handler) = makeVM()
        vm.triggerImprove()
        vm.finishWith(result: "a B c D")
        #expect(vm.canRegenerate)

        vm.regenerate()

        #expect(handler.calls == [.improve("a b c d"), .improve("a b c d")])
        #expect(vm.actionState == .running(progress: ""))
    }

    @Test("regenerate after Prompt reuses the last prompt text")
    func regeneratePrompt() {
        let (vm, handler) = makeVM()
        vm.promptDraft = "  make it rhyme  "
        vm.runPrompt()
        #expect(vm.lastPromptText == "make it rhyme")
        #expect(vm.promptDraft.isEmpty)
        vm.finishWith(result: "rhymed")
        #expect(vm.canRegenerate)

        vm.regenerate()

        #expect(handler.calls == [
            .prompt("make it rhyme", "a b c d"),
            .prompt("make it rhyme", "a b c d"),
        ])
    }

    @Test("regenerate after Translate keeps the current target language")
    func regenerateTranslate() {
        let (vm, handler) = makeVM()
        vm.targetLanguage = .french
        vm.triggerTranslate()
        vm.finishWith(result: "un deux")

        vm.regenerate()

        #expect(handler.calls.last == .translate("a b c d", .french))
    }

    @Test("regenerate after a custom AI action finds the action by id")
    func regenerateCustomAI() {
        let (vm, handler) = makeVM()
        let action = CustomAction(title: "Pirate", type: .ai, systemPrompt: "Talk like a pirate")
        vm.customActions = [action]
        vm.triggerCustomAction(action)
        vm.finishWith(result: "arr")
        #expect(vm.canRegenerate)

        vm.regenerate()

        #expect(handler.calls == [.custom(action.id, "a b c d"), .custom(action.id, "a b c d")])
    }

    @Test("scriptable showResult results cannot be regenerated")
    func scriptableCannotRegenerate() async {
        let (vm, handler) = makeVM()
        defer { withExtendedLifetime(handler) {} }
        let runner = StubScriptRunner()
        vm.scriptActionEngine = runner
        let action = CustomAction(
            title: "Echo", type: .shellScript, systemPrompt: "",
            scriptSource: "echo hi", afterRun: .showResult
        )
        vm.customActions = [action]
        vm.triggerCustomAction(action)
        await vm.scriptActionTask?.value

        #expect(vm.actionState == .result("script output"))
        #expect(!vm.canRegenerate)
    }

    @Test("dictionary results cannot be regenerated")
    func dictionaryCannotRegenerate() {
        let (vm, handler) = makeVM(text: "word")
        defer { withExtendedLifetime(handler) {} }
        vm.triggerDictionary()
        vm.finishWithDictionaryNotFound()

        #expect(!vm.canRegenerate)
    }

    @Test("no result means nothing to regenerate")
    func runningCannotRegenerate() {
        let (vm, handler) = makeVM()
        defer { withExtendedLifetime(handler) {} }
        vm.triggerImprove()
        #expect(!vm.canRegenerate)
    }
}
