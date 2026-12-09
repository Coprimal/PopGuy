// ModelListStore.swift
// PopGuy — ProviderLayer
//
// The "Load models" lists, shared by every Model field of a provider for the
// app session: loading once in one action card fills the menu in all of them.
// Memory only; nothing is written to UserDefaults or disk.

import Combine
import Foundation

@MainActor
final class ModelListStore: ObservableObject {

    static let shared = ModelListStore()

    /// One list per provider; Ollama and Custom also per base URL (their host is user-set).
    struct Key: Hashable, Sendable {
        let kind: ProviderKind
        let baseURL: String

        init(kind: ProviderKind, baseURL: URL?) {
            self.kind = kind
            switch kind {
            case .ollama, .custom:
                self.baseURL = baseURL?.absoluteString.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            default:
                self.baseURL = ""
            }
        }
    }

    @Published private(set) var lists: [Key: [String]] = [:]
    @Published private(set) var loading: Set<Key> = []

    /// Load `key.kind`'s models and store them. The network work runs off the main
    /// actor (the loader is @concurrent). A failed load keeps the previous list.
    @discardableResult
    func load(
        _ key: Key,
        apiKey: String,
        baseURL: URL?,
        session: URLSession = URLSession(configuration: .ephemeral)
    ) async throws -> [String] {
        loading.insert(key)
        defer { loading.remove(key) }
        let models = try await ModelListLoader.load(
            kind: key.kind, apiKey: apiKey, baseURL: baseURL, session: session)
        lists[key] = models
        return models
    }
}
