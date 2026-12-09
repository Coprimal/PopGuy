// FollowUpPinTests.swift
// PopGuyTests
//
// Tests for Pin: when the toolbar's Pin button shows (the Follow-up results,
// whatever the Follow-up setting says) and where a cascaded Follow-up window
// opens.

import ApplicationServices
import CoreGraphics
import Foundation
import Testing
@testable import PopGuy

// MARK: - No-op handler

@MainActor
private final class NoOpActionHandler: ToolbarActionHandling {
    func improve(text: String, viewModel: ToolbarViewModel) {}
    func shorten(text: String, viewModel: ToolbarViewModel) {}
    func proofread(text: String, viewModel: ToolbarViewModel) {}
    func translate(text: String, targetLanguage: TargetLanguage, viewModel: ToolbarViewModel) {}
    func custom(action: CustomAction, text: String, viewModel: ToolbarViewModel) {}
    func dictionary(text: String, targetLanguage: TargetLanguage, viewModel: ToolbarViewModel) {}
    func dictionary(text: String, config: DictionaryConfig, actionName: String, viewModel: ToolbarViewModel) {}
    func recordSpeak(text: String, engineLabel: String, accent: String, sourceBundleID: String?) {}
    func recordScriptAction(actionName: String, typeLabel: String, input: String, output: String, success: Bool, errorMessage: String?, startedAt: Date, sourceBundleID: String?) {}
    func prompt(promptText: String, text: String, viewModel: ToolbarViewModel) {}
    func cancel() {}
}

@MainActor
private func makeVM() -> (ToolbarViewModel, NoOpActionHandler) {
    let vm = ToolbarViewModel()
    let handler = NoOpActionHandler()
    vm.actionHandler = handler
    let ref = SourceElementRef(element: AXUIElementCreateSystemWide())
    vm.update(text: "a b c d", sourceElement: ref, screenRect: nil, sourceBundleID: nil)
    return (vm, handler)
}

// MARK: - Toolbar Pin button

@Suite("ToolbarViewModel pin")
@MainActor
struct ToolbarViewModelPinTests {

    @Test("Pin shows for an Improve result even with Follow-up off")
    func pinIgnoresFollowUpSetting() {
        let (vm, handler) = makeVM()
        defer { withExtendedLifetime(handler) {} }
        vm.followUpEnabled = false
        vm.triggerImprove()
        vm.finishWith(result: "a B c D")

        #expect(vm.canPin)
        #expect(!vm.canFollowUp)
    }

    @Test("Pin does not show while the action is still running")
    func pinHiddenWithoutResult() {
        let (vm, handler) = makeVM()
        defer { withExtendedLifetime(handler) {} }
        vm.triggerImprove()

        #expect(!vm.canPin)
    }
}

// MARK: - Cascade

@Suite("FollowUpPanelController cascade")
@MainActor
struct FollowUpPanelCascadeTests {

    @Test("a cascaded window moves right and down (AppKit y points up)")
    func cascadeMovesRightAndDown() {
        let last = CGRect(x: 100, y: 300, width: 464, height: 484)
        let anchor = FollowUpPanelController.cascadeAnchor(after: last)

        #expect(anchor.minX == last.minX + FollowUpPanelController.cascadeOffset)
        #expect(anchor.maxY == last.maxY - FollowUpPanelController.cascadeOffset)
    }

    @Test("a cascaded window past the screen edge is clamped inside it")
    func cascadeClampsToScreen() {
        let screen = CGRect(x: 0, y: 0, width: 1000, height: 800)
        let last = CGRect(x: 520, y: 0, width: 464, height: 484)
        let anchor = FollowUpPanelController.cascadeAnchor(after: last)
        let frame = FollowUpPanelController.initialFrame(near: anchor, zoom: 1, within: screen)

        #expect(frame.maxX <= screen.maxX - panelEdgeInset)
        #expect(frame.minY >= screen.minY + panelEdgeInset)
        #expect(screen.contains(frame))
    }
}
