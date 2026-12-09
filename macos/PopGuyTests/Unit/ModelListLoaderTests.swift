// ModelListLoaderTests.swift
// PopGuyTests
//
// Guards the "Load models" core (per-provider list request, list parsing and
// filtering) and its security rules (no API key in error captions, no
// cross-origin redirect). Network calls go through MockURLProtocol on a
// suite-unique host so parallel suites never share a handler slot.

import Foundation
import Testing
@testable import PopGuy

@Suite("ModelListLoader", .serialized)
struct ModelListLoaderTests {

    private static let mockHost = "modellistloader.test"

    private func mockSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [MockURLProtocol.self]
        return URLSession(configuration: config)
    }

    // MARK: - (a) Request per provider

    @Test("request targets each provider's list endpoint with the right auth")
    func requestPerProvider() throws {
        let openAI = try #require(try ModelListLoader.request(kind: .openAI, apiKey: "sk-o", baseURL: nil))
        #expect(openAI.url?.absoluteString == "https://api.openai.com/v1/models")
        #expect(openAI.value(forHTTPHeaderField: "Authorization") == "Bearer sk-o")
        #expect(openAI.timeoutInterval == 15)

        let anthropic = try #require(try ModelListLoader.request(kind: .anthropic, apiKey: "sk-a", baseURL: nil))
        #expect(anthropic.url?.absoluteString == "https://api.anthropic.com/v1/models?limit=1000")
        #expect(anthropic.value(forHTTPHeaderField: "x-api-key") == "sk-a")
        #expect(anthropic.value(forHTTPHeaderField: "anthropic-version") != nil)

        let gemini = try #require(try ModelListLoader.request(kind: .gemini, apiKey: "g-key", baseURL: nil))
        #expect(gemini.url?.absoluteString
                == "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000")
        #expect(gemini.value(forHTTPHeaderField: "x-goog-api-key") == "g-key")
        #expect(gemini.url?.absoluteString.contains("g-key") == false)

        let ollama = try #require(try ModelListLoader.request(
            kind: .ollama, apiKey: "", baseURL: URL(string: "http://localhost:11434/v1")))
        #expect(ollama.url?.absoluteString == "http://localhost:11434/v1/models")
        #expect(ollama.value(forHTTPHeaderField: "Authorization") == nil)

        #expect(throws: ModelListError.self) {
            _ = try ModelListLoader.request(kind: .custom, apiKey: "k", baseURL: nil)
        }
        #expect(try ModelListLoader.request(kind: .deepL, apiKey: "k", baseURL: nil) == nil)
    }

    // MARK: - (b) Parse

    @Test("OpenAI-shape list is sanitized, filtered, deduped and sorted")
    func parseOpenAIShape() throws {
        let body = Data("""
        {"data":[{"id":"gpt-b"},{"id":"text-embedding-3-small"},{"id":"gpt-a"},
                 {"id":"tts-1"},{"id":"whisper-1"},{"id":""},{"id":"  "},
                 {"id":"gpt-b"},{"id":" gpt-c "},{"id":"bad\\u0007id"},{"id":"gpt\\u202e-a"}]}
        """.utf8)
        #expect(try ModelListLoader.parse(body) == ["gpt-a", "gpt-b", "gpt-c"])
        #expect(try ModelListLoader.parse(Data(#"{"data":[]}"#.utf8)) == [])
        #expect(try ModelListLoader.parse(Data(#"{"object":"list","data":null}"#.utf8)) == [])
    }

    @Test("Gemini-shape list keeps generateContent models without the models/ prefix; non-JSON throws")
    func parseGeminiShapeAndGarbage() throws {
        let body = Data("""
        {"models":[
          {"name":"models/gemini-pro","supportedGenerationMethods":["generateContent","countTokens"]},
          {"name":"models/aqa","supportedGenerationMethods":["generateAnswer"]},
          {"name":"models/gemini-flash","supportedGenerationMethods":["generateContent"]},
          {"name":"llama3"}
        ]}
        """.utf8)
        #expect(try ModelListLoader.parse(body) == ["gemini-flash", "gemini-pro", "llama3"])

        #expect(throws: ModelListError.self) {
            _ = try ModelListLoader.parse(Data("<html><body>Login</body></html>".utf8))
        }
    }

    // MARK: - (c) Load + key never in the caption

    @Test("load returns the parsed list; a 401 echoing the key gives a caption without the key")
    func loadSuccessAndKeyScrubbed() async throws {
        let base = URL(string: "https://\(Self.mockHost)/v1")
        let key = "sk-secret-0123456789"
        defer { MockHandlerRegistry.shared.unregister(host: Self.mockHost) }

        MockURLProtocol.register(host: Self.mockHost) { _ in
            (MockHTTPResponse(statusCode: 200, headers: ["Content-Type": "application/json"]),
             Data(#"{"data":[{"id":"m-2"},{"id":"m-1"}]}"#.utf8))
        }
        let models = try await ModelListLoader.load(
            kind: .custom, apiKey: key, baseURL: base, session: mockSession())
        #expect(models == ["m-1", "m-2"])

        MockURLProtocol.register(host: Self.mockHost) { _ in
            (MockHTTPResponse(statusCode: 401, headers: ["Content-Type": "application/json"]),
             Data(#"{"error":{"message":"Incorrect API key provided: \#(key)."}}"#.utf8))
        }
        do {
            _ = try await ModelListLoader.load(
                kind: .custom, apiKey: key, baseURL: base, session: mockSession())
            Issue.record("Expected a 401 error")
        } catch {
            let message = ModelListLoader.message(for: error, apiKey: key)
            #expect(message.contains("401"))
            #expect(!message.contains(key))
            #expect(message.contains("[API key]"))
            #expect(message.count <= 160)
        }
    }

    // MARK: - (d) Redirect origin guard

    @Test("redirects are allowed only to the same scheme, host and port")
    func sameOriginRule() throws {
        let origin = try #require(URL(string: "https://api.example.com/v1/models"))
        let same = [
            "https://api.example.com/v1/models?after=x",
            "https://API.example.com:443/other",
        ]
        let other = [
            "https://evil.example.net/v1/models",
            "http://api.example.com/v1/models",
            "https://api.example.com:8443/v1/models",
        ]
        for s in same {
            #expect(ModelListLoader.isSameOrigin(origin, try #require(URL(string: s))), "\(s)")
        }
        for s in other {
            #expect(!ModelListLoader.isSameOrigin(origin, try #require(URL(string: s))), "\(s)")
        }
    }
}
