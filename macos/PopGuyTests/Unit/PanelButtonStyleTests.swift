// PanelButtonStyleTests.swift
// PopGuyTests
//
// The toolbar panel's footer buttons: an icon-only button is a circle
// (width = height) and a labelled one a capsule, both the same height so they
// line up in one row, at every zoom.

import AppKit
import SwiftUI
import Testing
@testable import PopGuy

@MainActor
@Suite("PanelButtonStyle")
struct PanelButtonStyleTests {

    private func size<V: View>(_ view: V) -> CGSize {
        NSHostingView(rootView: view).fittingSize
    }

    @Test("icon-only is a circle and a labelled button a capsule of the same height", arguments: [1.0, 1.5] as [CGFloat])
    func circleAndCapsuleShareHeight(zoom: CGFloat) {
        let height = NSFont.smallSystemFontSize * zoom * 2
        let font = Font.system(size: NSFont.smallSystemFontSize * zoom)

        let icon = size(
            Button {} label: { Image(systemName: "doc.on.doc").font(font) }
                .buttonStyle(PanelButtonStyle(height: height, iconOnly: true))
        )
        let labelled = size(
            Button {} label: { Label("Cancel", systemImage: "xmark").font(font) }
                .buttonStyle(PanelButtonStyle(height: height))
        )
        let prominent = size(
            Button {} label: { Label("Paste back", systemImage: "arrow.uturn.backward.circle").font(font) }
                .buttonStyle(PanelButtonStyle(height: height, prominent: true))
        )

        #expect(icon.width == height)
        #expect(icon.height == height)
        #expect(labelled.height == height)
        #expect(prominent.height == height)
        #expect(labelled.width > height, "A labelled button is a capsule, wider than tall.")
    }
}
