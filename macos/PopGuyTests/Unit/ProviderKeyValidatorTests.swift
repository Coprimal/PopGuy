// ProviderKeyValidatorTests.swift
// PopGuyTests
//
// Unit tests for validator routing: asserts that each ProviderKind builds the
// correct validation request (auth header, host) WITHOUT making live network calls.
//
// Strategy: test the underlying static request builders directly
// (GeminiProvider.makeValidationRequest, OpenAIProvider.makeValidationRequest)
// to assert the correct host and auth header are used per provider kind.
// This avoids network dependency while fully covering the routing contract.

import Foundation
import Testing
@testable import PopGuy

// MARK: - ValidatorRequestBuilderTests

@Suite("ValidatorRequestBuilders")
struct ValidatorRequestBuilderTests {

    // MARK: - Gemini validation request

    @Test("Gemini validation request uses x-goog-api-key header, NOT Authorization Bearer")
    func geminiValidationRequestUsesGoogApiKey() throws {
        let req = try GeminiProvider.makeValidationRequest(apiKey: "gapi-key-123")
        #expect(req.value(forHTTPHeaderField: "x-goog-api-key") == "gapi-key-123")
        #expect(req.value(forHTTPHeaderField: "Authorization") == nil)
    }

    @Test("Gemini validation request targets native Gemini host, NOT api.openai.com")
    func geminiValidationRequestTargetsNativeHost() throws {
        let req = try GeminiProvider.makeValidationRequest(apiKey: "gapi-key")
        #expect(req.url?.host == "generativelanguage.googleapis.com")
        #expect(req.url?.host != "api.openai.com")
    }

    @Test("Gemini validation request is GET /v1beta/models")
    func geminiValidationRequestIsGetModels() throws {
        let req = try GeminiProvider.makeValidationRequest(apiKey: "gapi-key")
        #expect(req.httpMethod == "GET")
        #expect(req.url?.path == "/v1beta/models")
    }

    // MARK: - GLM validation request

    @Test("GLM validation request uses Authorization Bearer header")
    func glmValidationRequestUsesBearerAuth() throws {
        let glmBase = try #require(ProviderKind.glm.defaultBaseURL)
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "glm-key-abc", baseURL: glmBase)
        let authHeader = try #require(req.value(forHTTPHeaderField: "Authorization"))
        #expect(authHeader.hasPrefix("Bearer "))
        #expect(authHeader.contains("glm-key-abc"))
    }

    @Test("GLM validation request targets api.z.ai, NOT api.openai.com")
    func glmValidationRequestTargetsZAI() throws {
        let glmBase = try #require(ProviderKind.glm.defaultBaseURL)
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "glm-key", baseURL: glmBase)
        #expect(req.url?.host == "api.z.ai")
        #expect(req.url?.host != "api.openai.com")
    }

    @Test("GLM validation request is GET /models endpoint")
    func glmValidationRequestIsGetModels() throws {
        let glmBase = try #require(ProviderKind.glm.defaultBaseURL)
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "glm-key", baseURL: glmBase)
        #expect(req.httpMethod == "GET")
        #expect(req.url?.path.hasSuffix("/models") == true)
    }

    // MARK: - Custom provider validation request

    @Test("Custom provider validation request uses Authorization Bearer header")
    func customValidationRequestUsesBearerAuth() throws {
        let customBase = try #require(URL(string: "https://my-llm.example.com/v1"))
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "custom-key-abc", baseURL: customBase)
        let authHeader = try #require(req.value(forHTTPHeaderField: "Authorization"))
        #expect(authHeader.hasPrefix("Bearer "))
        #expect(authHeader.contains("custom-key-abc"))
    }

    @Test("Custom provider validation request targets the supplied custom host")
    func customValidationRequestTargetsCustomHost() throws {
        let customBase = try #require(URL(string: "https://my-llm.example.com/v1"))
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "custom-key", baseURL: customBase)
        #expect(req.url?.host == "my-llm.example.com")
        #expect(req.url?.host != "api.openai.com")
    }

    @Test("Custom provider validation request is GET /models endpoint")
    func customValidationRequestIsGetModels() throws {
        let customBase = try #require(URL(string: "https://my-llm.example.com/v1"))
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "custom-key", baseURL: customBase)
        #expect(req.httpMethod == "GET")
        #expect(req.url?.path.hasSuffix("/models") == true)
    }

    @Test("Custom provider with trailing slash in base URL still produces clean /models path")
    func customValidationRequestWithTrailingSlashBaseURL() throws {
        let customBase = try #require(URL(string: "https://my-llm.example.com/v1/"))
        let req = try OpenAIProvider.makeValidationRequest(apiKey: "custom-key", baseURL: customBase)
        #expect(req.url?.path == "/v1/models")
    }
}

// MARK: - OpenRouterKeyValidationTests

/// OpenRouter's GET /models is public (200 for any key), so the key check must
/// hit the auth-protected GET /key (GitHub issue #19). Driven through `validate`
/// with MockURLProtocol so the routing is asserted on the real request.
@Suite("OpenRouterKeyValidation", .serialized)
struct OpenRouterKeyValidationTests {

    /// Lock-protected capture of the last request the mock received.
    final class RequestBox: @unchecked Sendable {
        private let lock = NSLock()
        private var _request: URLRequest?
        var request: URLRequest? {
            get { lock.withLock { _request } }
            set { lock.withLock { _request = newValue } }
        }
    }

    private static func mockSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [MockURLProtocol.self]
        return URLSession(configuration: config)
    }

    private static func register(host: String, status: Int, box: RequestBox? = nil) {
        MockURLProtocol.register(host: host) { req in
            box?.request = req
            return (MockHTTPResponse(statusCode: status, headers: ["Content-Type": "application/json"]),
                    Data("{}".utf8))
        }
    }

    @Test("OpenRouter key check is GET {base}/key with Bearer auth, default and overridden base")
    func openRouterValidationHitsKeyEndpoint() async throws {
        let box = RequestBox()
        Self.register(host: "openrouter.ai", status: 200, box: box)
        Self.register(host: "or-override.test", status: 200, box: box)
        defer {
            MockHandlerRegistry.shared.unregister(host: "openrouter.ai")
            MockHandlerRegistry.shared.unregister(host: "or-override.test")
        }

        try await ProviderKeyValidator.validate(kind: .openRouter, apiKey: "or-key-xyz", session: Self.mockSession())
        let req = try #require(box.request)
        #expect(req.httpMethod == "GET")
        #expect(req.url?.absoluteString == "https://openrouter.ai/api/v1/key")
        #expect(req.value(forHTTPHeaderField: "Authorization") == "Bearer or-key-xyz")

        try await ProviderKeyValidator.validate(
            kind: .openRouter, apiKey: "or-key-xyz",
            baseURL: URL(string: "https://or-override.test/api/v1/"), session: Self.mockSession())
        #expect(box.request?.url?.absoluteString == "https://or-override.test/api/v1/key")
    }

    @Test("OpenRouter 402 (no credit) counts as a valid key; 401 still throws")
    func openRouter402IsValidAnd401Throws() async throws {
        let host = "or-credit.test"
        let base = URL(string: "https://\(host)/api/v1")
        defer { MockHandlerRegistry.shared.unregister(host: host) }

        Self.register(host: host, status: 402)
        try await ProviderKeyValidator.validate(
            kind: .openRouter, apiKey: "or-key", baseURL: base, session: Self.mockSession())

        Self.register(host: host, status: 401)
        await #expect {
            try await ProviderKeyValidator.validate(
                kind: .openRouter, apiKey: "or-key", baseURL: base, session: Self.mockSession())
        } throws: { error in
            if case ProviderError.httpError(statusCode: 401, _) = error { return true }
            return false
        }
    }

    /// A free-tier OpenRouter account (never bought credits, or no credit left:
    /// 402) starts on the free router; any other answer keeps the paid default.
    @Test("OpenRouter key tier: is_free_tier or 402 is free; paid or unreadable is standard")
    func openRouterKeyTier() async throws {
        let host = "or-tier.test"
        let base = URL(string: "https://\(host)/api/v1")
        defer { MockHandlerRegistry.shared.unregister(host: host) }

        func tier(status: Int, body: String) async throws -> ProviderKeyTier {
            MockURLProtocol.register(host: host) { _ in
                (MockHTTPResponse(statusCode: status, headers: ["Content-Type": "application/json"]), Data(body.utf8))
            }
            return try await ProviderKeyValidator.validate(
                kind: .openRouter, apiKey: "or-key", baseURL: base, session: Self.mockSession())
        }

        #expect(try await tier(status: 200, body: #"{"data":{"is_free_tier":true}}"#) == .openRouterFree)
        #expect(try await tier(status: 402, body: "{}") == .openRouterFree)
        #expect(try await tier(status: 200, body: #"{"data":{"is_free_tier":false}}"#) == .standard)
        #expect(try await tier(status: 200, body: "{}") == .standard)
        #expect(try await tier(status: 200, body: "not json") == .standard)

        // A verified key always names its model, so the onboarding page can tell it
        // from a key saved earlier (nil there keeps the built-ins' model).
        #expect(ProviderKeyTier.openRouterFree.adoptionModel(for: .openRouter) == "openrouter/free")
        #expect(ProviderKeyTier.standard.adoptionModel(for: .openRouter) == ProviderKind.openRouter.defaultModel)
        #expect(ProviderKeyTier.standard.adoptionModel(for: .anthropic) == ProviderKind.anthropic.defaultModel)
    }
}

// MARK: - ProviderErrorDescriptionTests

@Suite("ProviderErrorDescription")
struct ProviderErrorDescriptionTests {

    @Test("HTTP 402 and 429 carry guidance; other statuses stay raw")
    func httpErrorGuidance() {
        #expect(ProviderError.httpError(statusCode: 402, body: "{\"error\":\"no credits\"}").errorDescription
            == "HTTP 402: Out of credits. Add credits to your provider account, or pick a free model (on OpenRouter, a model id that ends in \":free\"). Details: {\"error\":\"no credits\"}")
        #expect(ProviderError.httpError(statusCode: 429, body: nil).errorDescription
            == "HTTP 429: Rate limit or quota reached. Wait a moment and try again, or pick a model your plan includes (free tiers often leave out the larger models). Details: (no body)")
        #expect(ProviderError.httpError(statusCode: 500, body: "boom").errorDescription == "HTTP 500: boom")
    }
}
