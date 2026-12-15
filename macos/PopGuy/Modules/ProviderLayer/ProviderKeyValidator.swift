// ProviderKeyValidator.swift
// PopGuy — ProviderLayer
//
// Verifies an API key against its provider before it is saved to the Keychain.
// Each provider exposes a lightweight `makeValidationRequest` that hits an
// auth-only endpoint (model list / usage / language list / OpenRouter's key
// info) — no generation or translation tokens are consumed.
//
// Outcome contract:
//   • returns a tier    → the key authenticates (HTTP 2xx; for OpenRouter also
//                         402, an authenticated key with no credit)
//   • throws ProviderError.httpError(401/403) → the key is invalid
//   • throws ProviderError.httpError(other)   → reachable but not verifiable
//   • throws ProviderError.transport          → network failure (not "invalid")
// Callers distinguish these to show the right message (invalid vs. offline).

import Foundation

/// What a verified key says about its account, for the model a new key starts on.
nonisolated enum ProviderKeyTier: Sendable, Equatable {
    /// Any key with nothing to tell (every kind but OpenRouter, or a paid account).
    case standard
    /// An OpenRouter key whose account never bought credits or has none left:
    /// paid models answer 402 there (GitHub issue #19).
    case openRouterFree

    /// The model adoption starts `kind`'s actions on: the free router for a free-tier
    /// OpenRouter key, else the kind's default (nil for kinds without one).
    func adoptionModel(for kind: ProviderKind) -> String? {
        switch self {
        case .standard: return kind.defaultModel
        case .openRouterFree: return ProviderKind.openRouterFreeModel
        }
    }
}

/// Stateless validator that checks an API key authenticates with its provider.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target)
// so the network round-trip runs off the main thread. All parameters are Sendable.
nonisolated enum ProviderKeyValidator {

    /// Verify that `apiKey` authenticates with `kind`'s API.
    ///
    /// - Parameters:
    ///   - kind: The provider to validate against.
    ///   - apiKey: The API key to test.
    ///   - baseURL: An optional endpoint override. Used for `.custom` (which has no
    ///     fixed host) so validation can target the user-configured endpoint.
    ///     Ignored for `.gemini` (which always uses its native REST API regardless).
    ///     For `.glm`/`.openRouter` the provider's `defaultBaseURL` takes precedence
    ///     unless overridden by a non-nil value here.
    /// - Returns: `.openRouterFree` for an OpenRouter key on a free-tier account
    ///   (GET /key reports `is_free_tier`, or answers 402); `.standard` otherwise.
    /// - Throws: `ProviderError` on any non-2xx response or transport failure.
    ///           Ollama needs no key and validates trivially.
    @discardableResult
    static func validate(
        kind: ProviderKind,
        apiKey: String,
        baseURL: URL? = nil,
        session: URLSession = URLSession(configuration: .ephemeral)
    ) async throws -> ProviderKeyTier {
        let request: URLRequest
        switch kind {
        case .openAI:
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey)
        case .anthropic:
            request = try AnthropicProvider.makeValidationRequest(apiKey: apiKey)
        case .deepL:
            request = try DeepLProvider.makeValidationRequest(apiKey: apiKey)
        case .googleTranslate:
            request = try GoogleTranslateProvider.makeValidationRequest(apiKey: apiKey)
        case .ollama, .mlxLocal:
            // Keyless local providers — nothing to validate.
            return .standard
        case .claudeCLI, .codexCLI, .geminiCLI:
            // CLI providers authenticate via subscription/OAuth (macOS Keychain or
            // dotfile credentials). No API key to validate.
            return .standard
        case .custom:
            // Custom endpoints have no fixed URL; can only validate when the caller
            // supplies the user-configured endpoint. The wire format is OpenAI-compatible
            // (GET /models + Authorization: Bearer).
            guard let endpoint = baseURL else { return .standard }
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey, baseURL: endpoint)
        case .gemini:
            // Gemini uses x-goog-api-key, not Bearer, and its own native base URL.
            // Delegate to GeminiProvider which knows the correct endpoint and auth.
            // A caller-supplied baseURL is intentionally ignored here.
            request = try GeminiProvider.makeValidationRequest(apiKey: apiKey)
        case .glm:
            // OpenAI-wire-compatible: GLM's GET /models is auth-protected, so it
            // verifies the key. Prefer an explicit caller-supplied baseURL; fall
            // back to the provider's known fixed endpoint.
            guard let endpoint = baseURL ?? kind.defaultBaseURL else { return .standard }
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey, baseURL: endpoint)
        case .openRouter:
            // OpenRouter's GET /models is public (200 for any key), so verify with
            // GET /key, which needs a valid key (GitHub issue #19).
            guard let endpoint = baseURL ?? kind.defaultBaseURL else { return .standard }
            request = try makeOpenRouterKeyRequest(apiKey: apiKey, baseURL: endpoint)
        }

        let client = HTTPClient(session: session)
        // rawData throws ProviderError.httpError on non-2xx and .transport on
        // a non-HTTP response; a 2xx return value means the key authenticated.
        let data: Data
        do {
            data = try await client.rawData(for: request)
        } catch ProviderError.httpError(statusCode: 402, _) where kind == .openRouter {
            // 402: the key authenticated but the account has no credit left.
            return .openRouterFree
        }
        guard kind == .openRouter else { return .standard }
        return isOpenRouterFreeTier(data) ? .openRouterFree : .standard
    }

    /// GET /key's `data.is_free_tier` (true while the account never bought
    /// credits). A missing or unreadable field counts as not free.
    private static func isOpenRouterFreeTier(_ data: Data) -> Bool {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let info = object["data"] as? [String: Any] else { return false }
        return info["is_free_tier"] as? Bool ?? false
    }

    /// GET {base}/key with Bearer auth (base trailing slashes stripped, as for /models).
    private static func makeOpenRouterKeyRequest(apiKey: String, baseURL: URL) throws -> URLRequest {
        var base = baseURL.absoluteString
        while base.hasSuffix("/") { base.removeLast() }
        guard let url = URL(string: "\(base)/key") else {
            throw ProviderError.transport("Invalid base URL: \(base)")
        }
        var req = URLRequest(url: url)
        req.httpMethod = "GET"
        req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
        return req
    }
}
