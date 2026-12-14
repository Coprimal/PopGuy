// ModelSearchTests.swift
// PopGuyTests
//
// Guards the "Load models" picker's search: every word must match, whole-word
// hits rank above scattered letters, segment edges rank higher, ties go to the
// shorter id and then keep the list order. Mirrored by
// windows/tests/PopGuy.Tests/Core/ModelSearchTests.cs.

import Testing
@testable import PopGuy

@Suite("ModelSearch")
struct ModelSearchTests {
    private let models = [
        "anthropic/claude-3.5-sonnet",
        "anthropic/claude-sonnet-4",
        "openai/gpt-4o-mini",
        "openai/gpt-4o",
        "google/gemini-2.5-flash",
        "qwen/qwen3-coder",
    ]

    @Test("An empty or blank query keeps the whole list in order")
    func emptyQuery() {
        #expect(ModelSearch.filter(models, query: "") == models)
        #expect(ModelSearch.filter(models, query: "   ") == models)
    }

    @Test("Matching ignores case and needs every word")
    func everyWord() {
        #expect(ModelSearch.filter(models, query: "CLAUDE sonnet 4") == ["anthropic/claude-sonnet-4"])
        #expect(ModelSearch.filter(models, query: "gemini coder").isEmpty)
    }

    @Test("Scattered letters match, below whole-word hits")
    func fuzzy() {
        #expect(ModelSearch.filter(models, query: "gflash") == ["google/gemini-2.5-flash"])
        #expect(ModelSearch.filter(models, query: "qcoder") == ["qwen/qwen3-coder"])
        // Whole "abc" (longer id) beats the scattered a-b-c.
        #expect(ModelSearch.filter(["x/a-b-c", "long/vendor/abcdef"], query: "abc") == ["long/vendor/abcdef", "x/a-b-c"])
    }

    @Test("Equal scores go to the shorter id, then keep the list order")
    func ranking() {
        #expect(ModelSearch.filter(models, query: "gpt-4o") == ["openai/gpt-4o", "openai/gpt-4o-mini"])
        #expect(ModelSearch.filter(models, query: "openai/gpt-4o").first == "openai/gpt-4o")
        #expect(ModelSearch.filter(models, query: "claude") == ["anthropic/claude-sonnet-4", "anthropic/claude-3.5-sonnet"])
        #expect(ModelSearch.filter(["b/x-1", "a/x-2"], query: "x") == ["b/x-1", "a/x-2"])
    }

    @Test("No match gives an empty list")
    func noMatch() {
        #expect(ModelSearch.filter(models, query: "llama").isEmpty)
    }
}
