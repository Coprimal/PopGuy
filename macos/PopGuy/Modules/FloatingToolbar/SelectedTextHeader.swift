// SelectedTextHeader.swift
// PopGuy
//
// Shows the user's selected text above an AI result, in its own quieter
// style: smaller secondary text on a subtle rounded fill, led by a quote glyph.
// Callers attach any tooltip (`.toolbarTooltip` / `.hoverTooltip`).

import AppKit
import SwiftUI

struct SelectedTextHeader: View {
    let text: String
    /// Toolbar zoom scalar; scales font, glyph, padding and corner radius.
    let zoom: CGFloat

    /// Collapses every whitespace run (spaces, tabs, newlines) to one space
    /// and trims the ends, so a multi-line selection reads as one line.
    static func displayText(_ text: String) -> String {
        text.split(whereSeparator: \.isWhitespace)
            .joined(separator: " ")
    }

    private var metrics: ToolbarMetrics { ToolbarMetrics(zoom: zoom) }

    /// Caption size, like the toolbar's other chrome captions, so the header
    /// stays below every result font size.
    private var fontSize: CGFloat {
        NSFont.preferredFont(forTextStyle: .caption1).pointSize * zoom
    }

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 6 * zoom) {
            Image(systemName: "text.quote")
                .font(.system(size: fontSize * 0.9, weight: .medium))
            Text(Self.displayText(text))
                .font(.system(size: fontSize))
                .lineLimit(2)
                .truncationMode(.tail)
                .multilineTextAlignment(.leading)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .foregroundStyle(.secondary)
        .padding(.horizontal, 8 * zoom)
        .padding(.vertical, 6 * zoom)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            RoundedRectangle(cornerRadius: metrics.controlRadius, style: .continuous)
                .fill(Color.primary.opacity(0.06))
        )
    }
}
