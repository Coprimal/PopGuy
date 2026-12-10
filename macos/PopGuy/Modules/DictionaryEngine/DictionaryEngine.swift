// DictionaryEngine.swift
// PopGuy — DictionaryEngine
//
// Performs typed dictionary lookups through one provider or all providers.
//
// ISOLATION CHOICE: DictionaryEngine is nonisolated (a plain struct).
// Configuration is captured as Sendable values before calling lookup().

import Foundation

// MARK: - DictionaryEngine

/// Resolves and dispatches dictionary lookups.
nonisolated struct DictionaryEngine: Sendable {
    private let providerFactory: @Sendable (DictionaryProviderKind) -> any DictionaryProvider

    init(
        providerFactory: @escaping @Sendable (DictionaryProviderKind) -> any DictionaryProvider = {
            DictionaryProviderFactory.make($0)
        }
    ) {
        self.providerFactory = providerFactory
    }

    func lookup(
        term: String,
        config: DictionaryConfig,
        babylonDictionaries: [BabylonDictionary] = []
    ) async throws -> DictionaryProviderResult {
        do {
            return try await lookup(term: term, kind: config.provider, config: config, babylonDictionaries: babylonDictionaries)
        } catch {
            // minhqnd unreachable or unreadable (its service went offline with
            // HTTP 402): retry once on Free Dictionary API and label the result so.
            // A miss or a rate limit is a real answer and does not fall back.
            let firstError = Self.lookupError(error)
            guard config.provider == .minhqnd, !Task.isCancelled,
                  firstError != .notFound, firstError != .rateLimited
            else { throw error }
            do {
                return try await lookup(term: term, kind: .freeDictionaryAPI, config: config, babylonDictionaries: babylonDictionaries)
            } catch {
                if Task.isCancelled { throw error }
                throw Self.combinedError([
                    (config.provider, firstError),
                    (.freeDictionaryAPI, Self.lookupError(error)),
                ])
            }
        }
    }

    private func lookup(
        term: String,
        kind: DictionaryProviderKind,
        config: DictionaryConfig,
        babylonDictionaries: [BabylonDictionary]
    ) async throws -> DictionaryProviderResult {
        let provider = makeProvider(for: kind, babylonDictionaries: babylonDictionaries)
        let entry = try await provider.lookup(
            term: term,
            sourceLanguage: nil,
            definitionLanguage: config.definitionLanguage
        )
        return DictionaryProviderResult(providerKind: kind, entry: entry)
    }

    /// Looks up a term across every dictionary provider concurrently.
    ///
    /// Providers that return `.notFound` are omitted. If any provider succeeds,
    /// provider errors are suppressed so useful definitions can still be shown.
    /// If no provider succeeds: a rate limit wins, then a miss (an unreachable
    /// source does not hide another source's "no definition"), and when every
    /// provider failed the error names the failing sources instead of a raw
    /// HTTP status.
    func lookupAll(
        term: String,
        config: DictionaryConfig,
        babylonDictionaries: [BabylonDictionary] = []
    ) async throws -> [DictionaryProviderResult] {
        let trimmed = term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw DictionaryLookupError.notFound }

        let hasEnabledBabylonDictionary = babylonDictionaries.contains { $0.isEnabled }
        let kinds = DictionaryProviderKind.allCases.filter {
            if $0 == .babylonBGL {
                return hasEnabledBabylonDictionary
                    && $0.canParticipateInLookupAll(definitionLanguage: config.definitionLanguage)
            }
            return $0.canParticipateInLookupAll(definitionLanguage: config.definitionLanguage)
        }
        let outcomes = await withTaskGroup(
            of: DictionaryProviderLookupOutcome.self,
            returning: [DictionaryProviderLookupOutcome].self
        ) { group in
            for kind in kinds {
                let provider = makeProvider(for: kind, babylonDictionaries: babylonDictionaries)
                group.addTask {
                    do {
                        let entry = try await provider.lookup(
                            term: trimmed,
                            sourceLanguage: nil,
                            definitionLanguage: config.definitionLanguage
                        )
                        return .success(DictionaryProviderResult(providerKind: kind, entry: entry))
                    } catch DictionaryLookupError.notFound {
                        return .notFound(kind)
                    } catch let error as DictionaryLookupError {
                        return .failure(kind, error)
                    } catch {
                        return .failure(kind, .network(underlying: error.localizedDescription))
                    }
                }
            }

            var collected: [DictionaryProviderLookupOutcome] = []
            for await outcome in group {
                collected.append(outcome)
            }
            return collected
        }

        let successesByKind = Dictionary(
            uniqueKeysWithValues: outcomes.compactMap { outcome -> (DictionaryProviderKind, DictionaryProviderResult)? in
                guard case .success(let result) = outcome else { return nil }
                return (result.providerKind, result)
            }
        )
        let successes = kinds.compactMap { successesByKind[$0] }
        if !successes.isEmpty {
            return successes
        }

        throw Self.combinedError(outcomes.compactMap { $0.failure })
    }

    private static func lookupError(_ error: any Error) -> DictionaryLookupError {
        error as? DictionaryLookupError ?? .network(underlying: error.localizedDescription)
    }

    /// The error when no provider answered: a rate limit, else not found (an
    /// unreachable source never hides a miss), else every source failed and the
    /// message names them in provider order instead of a raw HTTP status.
    private static func combinedError(
        _ failures: [(kind: DictionaryProviderKind, error: DictionaryLookupError)]
    ) -> DictionaryLookupError {
        if failures.contains(where: { $0.error == .rateLimited }) {
            return .rateLimited
        }
        if failures.isEmpty || failures.contains(where: { $0.error == .notFound }) {
            return .notFound
        }
        let failedKinds = Set(failures.map(\.kind))
        let names = DictionaryProviderKind.allCases.filter { failedKinds.contains($0) }.map(\.displayName)
        return .network(underlying: unavailableMessage(names))
    }

    /// "A is", "A and B are", "A, B and C are" ... "unavailable right now."
    private static func unavailableMessage(_ names: [String]) -> String {
        guard let last = names.last else { return "Dictionary sources are unavailable right now." }
        if names.count == 1 { return "\(last) is unavailable right now." }
        return "\(names.dropLast().joined(separator: ", ")) and \(last) are unavailable right now."
    }

    private func makeProvider(
        for kind: DictionaryProviderKind,
        babylonDictionaries: [BabylonDictionary]
    ) -> any DictionaryProvider {
        switch kind {
        case .babylonBGL:
            BabylonBGLDictionaryProvider(dictionaries: babylonDictionaries)
        case .macOSBuiltin, .minhqnd, .freeDictionaryAPI:
            providerFactory(kind)
        }
    }
}

private enum DictionaryProviderLookupOutcome: Sendable {
    case success(DictionaryProviderResult)
    case notFound(DictionaryProviderKind)
    case failure(DictionaryProviderKind, DictionaryLookupError)

    /// A provider that did not answer, with why (a miss counts as `.notFound`).
    nonisolated var failure: (kind: DictionaryProviderKind, error: DictionaryLookupError)? {
        switch self {
        case .success: return nil
        case .notFound(let kind): return (kind, .notFound)
        case .failure(let kind, let error): return (kind, error)
        }
    }
}
