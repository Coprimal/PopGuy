// LoadedModelsPopover.swift
// PopGuy — UI/SettingsWindow/Components
//
// The "N models" popover of a Model field: a search field over the loaded ids
// (fuzzy, ranked by ModelSearch) and the matching ids, the current one checked.
// A popover, not a Menu: a Menu cannot hold a text field, and OpenRouter alone
// lists 400+ ids. It opens on the current id; Return picks the highlighted id
// (once typing starts, the top match by default); the arrow keys move the
// highlight on macOS 14+; Esc closes.
//
// Isolation: @MainActor — implicitly via SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor.

import SwiftUI

struct LoadedModelsPopover: View {
    let models: [String]
    let current: String
    let onPick: (String) -> Void

    @State private var query = ""
    /// `models` filtered by `query`, recomputed only when either changes (not on
    /// every hover, which redraws the body).
    @State private var matches: [String]
    /// The id Return picks; nil (or an id no longer listed) means the current id
    /// before any typing, else the top match.
    @State private var highlighted: String?
    /// Set by the arrow keys only, so hovering a row never scrolls the list.
    @State private var scrollTarget: String?
    @FocusState private var searchFocused: Bool

    init(models: [String], current: String, onPick: @escaping (String) -> Void) {
        self.models = models
        self.current = current
        self.onPick = onPick
        _matches = State(initialValue: models)
    }

    private static let rowHeight: CGFloat = 26
    private static let maxListHeight: CGFloat = 320

    var body: some View {
        // Before any typing the current id leads; once filtered, the top match.
        let searching = !query.trimmingCharacters(in: .whitespaces).isEmpty
        let active = highlighted.flatMap { matches.contains($0) ? $0 : nil }
            ?? (!searching && matches.contains(current) ? current : matches.first)
        VStack(spacing: 8) {
            searchField(matches: matches, active: active)
            Group {
                if matches.isEmpty {
                    Text("No matching models")
                        .font(.settingsCaption)
                        .foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    list(matches, active: active)
                }
            }
            // Sized for the whole list, so the popover keeps its height while filtering.
            .frame(height: min(CGFloat(models.count) * Self.rowHeight, Self.maxListHeight))
        }
        .padding(10)
        .frame(width: 340)
        .onChange(of: query) { newQuery in
            highlighted = nil
            matches = ModelSearch.filter(models, query: newQuery)
        }
        .onChange(of: models) { newModels in
            matches = ModelSearch.filter(newModels, query: query)
        }
    }

    // MARK: - Search field

    private func searchField(matches: [String], active: String?) -> some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass")
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
            TextField("Search models\u{2026}", text: $query)
                .textFieldStyle(.plain)
                .focused($searchFocused)
                .modifier(NoFocusRing())
                .accessibilityLabel("Search models")
                .onSubmit {
                    if let active { onPick(active) }
                }
                .modifier(ArrowKeyHighlight(matches: matches, active: active, highlighted: $highlighted, scrollTarget: $scrollTarget))
            if !query.isEmpty {
                Button {
                    query = ""
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(RowIconButtonStyle())
                .accessibilityLabel("Clear search")
                .hoverTooltip("Clear search")
            }
        }
        .padding(.horizontal, 10)
        .frame(height: 28)
        .background(
            Capsule()
                .fill(Palette.inputSurface)
                .overlay(
                    Capsule().strokeBorder(
                        searchFocused ? Color.accentColor : Palette.surfaceBorder,
                        lineWidth: searchFocused ? 1.5 : 1)
                )
        )
        // Next run-loop turn, once the popover's window is key.
        .onAppear { DispatchQueue.main.async { searchFocused = true } }
    }

    // MARK: - List

    private func list(_ matches: [String], active: String?) -> some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 0) {
                    ForEach(matches, id: \.self) { id in
                        row(id, isActive: id == active)
                            .id(id)
                    }
                }
            }
            .onChange(of: scrollTarget) { id in
                if let id { proxy.scrollTo(id) }
            }
            // A new query starts at the top match, wherever the list was scrolled.
            .onChange(of: matches) { newMatches in
                if let top = newMatches.first { proxy.scrollTo(top, anchor: .top) }
            }
            // Opens on the current id.
            .onAppear {
                if let active { proxy.scrollTo(active, anchor: .center) }
            }
        }
    }

    private func row(_ id: String, isActive: Bool) -> some View {
        Button {
            onPick(id)
        } label: {
            HStack(spacing: 6) {
                Image(systemName: "checkmark")
                    .font(.caption.weight(.semibold))
                    .opacity(id == current ? 1 : 0)
                    .accessibilityHidden(true)
                Text(id)
                    .lineLimit(1)
                    .truncationMode(.middle)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 8)
            .frame(height: Self.rowHeight)
            .contentShape(Rectangle())
            .background(
                RoundedRectangle(cornerRadius: 6)
                    .fill(isActive ? Color.accentColor.opacity(0.18) : .clear)
            )
        }
        .buttonStyle(.plain)
        .onHover { inside in
            if inside { highlighted = id }
        }
        .accessibilityAddTraits(id == current ? .isSelected : [])
    }
}

/// Up/Down in the search field move the highlight (macOS 14+; `onKeyPress` is not on 13).
private struct ArrowKeyHighlight: ViewModifier {
    let matches: [String]
    let active: String?
    @Binding var highlighted: String?
    @Binding var scrollTarget: String?

    func body(content: Content) -> some View {
        if #available(macOS 14, *) {
            content
                .onKeyPress(.downArrow) { move(by: 1) }
                .onKeyPress(.upArrow) { move(by: -1) }
        } else {
            content
        }
    }

    @available(macOS 14, *)
    private func move(by step: Int) -> KeyPress.Result {
        guard !matches.isEmpty else { return .ignored }
        let index = active.flatMap { matches.firstIndex(of: $0) } ?? 0
        let next = matches[min(max(index + step, 0), matches.count - 1)]
        highlighted = next
        scrollTarget = next
        return .handled
    }
}
