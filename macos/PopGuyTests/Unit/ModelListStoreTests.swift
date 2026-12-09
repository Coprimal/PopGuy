// ModelListStoreTests.swift
// PopGuyTests
//
// Guards the shared "Load models" cache: lists are kept per provider and, for
// Custom/Ollama, per base URL; a failed reload keeps the list already loaded.

import Foundation
import Testing
@testable import PopGuy

@Suite("ModelListStore", .serialized)
@MainActor
struct ModelListStoreTests {

    private func mockSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [MockURLProtocol.self]
        return URLSession(configuration: config)
    }

    nonisolated private static func json(_ body: String, status: Int = 200) -> (MockHTTPResponse, Data) {
        (MockHTTPResponse(statusCode: status, headers: ["Content-Type": "application/json"]), Data(body.utf8))
    }

    @Test("Custom lists are kept per base URL; a failed reload keeps the previous list")
    func perBaseURLAndFailedReload() async throws {
        let hostA = "modelliststore-a.test", hostB = "modelliststore-b.test"
        defer {
            MockHandlerRegistry.shared.unregister(host: hostA)
            MockHandlerRegistry.shared.unregister(host: hostB)
        }
        MockURLProtocol.register(host: hostA) { _ in Self.json(#"{"data":[{"id":"a-1"}]}"#) }
        MockURLProtocol.register(host: hostB) { _ in Self.json(#"{"data":[{"id":"b-1"},{"id":"b-2"}]}"#) }

        let store = ModelListStore()
        let urlA = URL(string: "https://\(hostA)/v1"), urlB = URL(string: "https://\(hostB)/v1")
        let keyA = ModelListStore.Key(kind: .custom, baseURL: urlA)
        let keyB = ModelListStore.Key(kind: .custom, baseURL: urlB)
        #expect(keyA != keyB)

        try await store.load(keyA, apiKey: "", baseURL: urlA, session: mockSession())
        try await store.load(keyB, apiKey: "", baseURL: urlB, session: mockSession())
        #expect(store.lists[keyA] == ["a-1"])
        #expect(store.lists[keyB] == ["b-1", "b-2"])

        MockURLProtocol.register(host: hostA) { _ in Self.json(#"{"error":"down"}"#, status: 500) }
        await #expect(throws: (any Error).self) {
            try await store.load(keyA, apiKey: "", baseURL: urlA, session: self.mockSession())
        }
        #expect(store.lists[keyA] == ["a-1"])
        #expect(store.loading.isEmpty)
    }
}
