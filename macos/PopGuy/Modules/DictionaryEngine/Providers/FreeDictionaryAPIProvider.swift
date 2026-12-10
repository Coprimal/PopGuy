// FreeDictionaryAPIProvider.swift
// PopGuy — DictionaryEngine
//
// Dictionary lookup via freedictionaryapi.com (Wiktionary-backed): entries in
// many languages, plus Wiktionary translations from English into the
// definition language.

import Foundation

// MARK: - FreeDictionaryAPIProvider

nonisolated struct FreeDictionaryAPIProvider: DictionaryProvider {
    private static let baseURL = "https://freedictionaryapi.com/api/v1/entries"

    /// Ephemeral session with a short timeout — the toolbar is staring at the user
    /// while a lookup is in flight, so the shared session's 60s default is far too
    /// long. Mirrors `DictionaryAudioEngine`'s ephemeral + 4s request timeout.
    private static let defaultSession: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 8
        config.timeoutIntervalForResource = 8
        config.httpCookieAcceptPolicy = .never
        return URLSession(configuration: config)
    }()

    private let session: URLSession

    /// Production initializer — uses the shared ephemeral session.
    init() {
        self.session = Self.defaultSession
    }

    /// Test-only initializer — injects a session configured with a custom
    /// `URLProtocol` to stub responses without hitting the network.
    init(session: URLSession) {
        self.session = session
    }

    func lookup(
        term: String,
        sourceLanguage: String?,
        definitionLanguage: String?
    ) async throws -> DictionaryEntry {
        let trimmed = term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { throw DictionaryLookupError.notFound }

        let source = Self.languageCode(sourceLanguage)
        let target = Self.languageCode(definitionLanguage)

        if let source {
            // Source language known: its own entries, with the definition
            // language's Wiktionary translations when that language differs.
            let translationLanguage = target == source ? nil : target
            return try await fetch(term: trimmed, language: source, translationLanguage: translationLanguage)
        }
        if let target, target != "en" {
            // Auto source: the word may be in the definition language itself
            // (e.g. a Vietnamese word looked up for Vietnamese). On a miss, look it
            // up in English and show the definition language's translations.
            do {
                return try await fetch(term: trimmed, language: target, translationLanguage: nil)
            } catch DictionaryLookupError.notFound {
                return try await fetch(term: trimmed, language: "en", translationLanguage: target)
            }
        }
        return try await fetch(term: trimmed, language: "en", translationLanguage: nil)
    }

    private static func languageCode(_ language: String?) -> String? {
        guard let code = language?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(),
              !code.isEmpty
        else { return nil }
        return code
    }

    /// One request to `/<language>/<term>`, adding `?translations=true` and
    /// mapping that language's translations onto the senses when
    /// `translationLanguage` is set.
    private func fetch(
        term: String,
        language: String,
        translationLanguage: String?
    ) async throws -> DictionaryEntry {
        guard
            var components = URLComponents(string: Self.baseURL),
            let encodedLanguage = language.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed),
            let encodedTerm = term.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed)
        else {
            throw DictionaryLookupError.network(underlying: "Invalid lookup URL")
        }
        components.percentEncodedPath += "/\(encodedLanguage)/\(encodedTerm)"
        if translationLanguage != nil {
            components.queryItems = [URLQueryItem(name: "translations", value: "true")]
        }
        guard let url = components.url else {
            throw DictionaryLookupError.network(underlying: "Invalid lookup URL")
        }

        let (data, response) = try await session.data(from: url)
        guard let http = response as? HTTPURLResponse else {
            throw DictionaryLookupError.network(underlying: "Non-HTTP response")
        }
        if http.statusCode == 429 {
            throw DictionaryLookupError.rateLimited
        }
        guard (200..<300).contains(http.statusCode) else {
            if http.statusCode == 404 {
                throw DictionaryLookupError.notFound
            }
            throw DictionaryLookupError.network(underlying: "HTTP \(http.statusCode)")
        }

        let payload: FreeDictResponse
        do {
            payload = try JSONDecoder().decode(FreeDictResponse.self, from: data)
        } catch {
            throw DictionaryLookupError.decoding(error.localizedDescription)
        }

        let entries = payload.entries ?? []
        guard !entries.isEmpty else { throw DictionaryLookupError.notFound }

        let headword = payload.word ?? term
        let lexicalEntries = entries.map { mapEntry($0, translationLanguage: translationLanguage) }

        return DictionaryEntry(
            headword: headword,
            lexicalEntries: lexicalEntries,
            sourceName: "Free Dictionary API",
            rawText: nil
        )
    }

    // MARK: - Mapping

    private func mapEntry(_ entry: FreeDictEntry, translationLanguage: String?) -> LexicalEntry {
        let pronunciations = (entry.pronunciations ?? []).compactMap { p -> Pronunciation? in
            guard let ipa = p.text, !ipa.isEmpty else { return nil }
            return Pronunciation(ipa: ipa, tags: p.tags ?? [])
        }

        let entrySynonyms = entry.synonyms ?? []
        let senses = (entry.senses ?? []).compactMap { sense -> Sense? in
            guard let definition = sense.definition, !definition.isEmpty else { return nil }
            let examples = (sense.examples ?? []).filter { !$0.isEmpty }
            let synonyms = (sense.synonyms ?? []) + entrySynonyms
            return Sense(
                definition: Self.translatedDefinition(definition, sense: sense, language: translationLanguage),
                examples: examples,
                synonyms: synonyms
            )
        }

        return LexicalEntry(
            language: entry.language?.name ?? entry.language?.code,
            partOfSpeech: entry.partOfSpeech,
            pronunciations: pronunciations,
            senses: senses,
            audioURL: nil
        )
    }

    /// `<w1>, <w2> — <definition>` when the sense (or its subsenses) has
    /// translations into `language`; the English definition unchanged otherwise.
    private static func translatedDefinition(
        _ definition: String,
        sense: FreeDictSense,
        language: String?
    ) -> String {
        guard let language else { return definition }
        // The sense's own translations, then one level of subsenses'.
        let translations = (sense.translations ?? [])
            + (sense.subsenses ?? []).flatMap { $0.translations ?? [] }
        var words: [String] = []
        for translation in translations {
            guard translation.language?.code?.lowercased() == language,
                  let word = translation.word?.trimmingCharacters(in: .whitespacesAndNewlines),
                  !word.isEmpty,
                  !words.contains(word)
            else { continue }
            words.append(word)
        }
        guard !words.isEmpty else { return definition }
        return "\(words.joined(separator: ", ")) \u{2014} \(definition)"
    }
}

// MARK: - JSON models

private nonisolated struct FreeDictResponse: Decodable {
    let word: String?
    let entries: [FreeDictEntry]?
}

private nonisolated struct FreeDictEntry: Decodable {
    let language: FreeDictLanguage?
    let partOfSpeech: String?
    let pronunciations: [FreeDictPronunciation]?
    let senses: [FreeDictSense]?
    let synonyms: [String]?
}

private nonisolated struct FreeDictLanguage: Decodable {
    let code: String?
    let name: String?
}

private nonisolated struct FreeDictPronunciation: Decodable {
    let text: String?
    let tags: [String]?
}

private nonisolated struct FreeDictSense: Decodable {
    let definition: String?
    let examples: [String]?
    let synonyms: [String]?
    /// Present only with `?translations=true`.
    let translations: [FreeDictTranslation]?
    let subsenses: [FreeDictSubsense]?
}

private nonisolated struct FreeDictSubsense: Decodable {
    let translations: [FreeDictTranslation]?
}

private nonisolated struct FreeDictTranslation: Decodable {
    let language: FreeDictLanguage?
    let word: String?
}