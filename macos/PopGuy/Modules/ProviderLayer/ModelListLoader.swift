// ModelListLoader.swift
// PopGuy — ProviderLayer
//
// Lists the models a provider offers through its official list endpoint, for
// the Settings "Load models" button. Stateless: the shared in-memory list
// lives in ModelListStore.
//
// Safety rules (the list and error text come from user-configured, untrusted
// endpoints for Custom/Ollama):
//   • 15 s request timeout, response body capped at 4 MB (refused, not truncated)
//   • redirects only to the same scheme, host and port (the key never leaves
//     the origin the user configured)
//   • ids are sanitized plain strings; error captions are capped and never
//     contain the API key

import Foundation

/// Errors specific to loading a model list.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated enum ModelListError: Error, Sendable, LocalizedError {
    /// The provider has no endpoint to call (Custom without a base URL).
    case noEndpoint
    /// The answer is not JSON, or has neither a `data` nor a `models` list.
    case notAModelList
    /// The answer is larger than the body cap.
    case tooLarge

    var errorDescription: String? {
        switch self {
        case .noEndpoint:    return "Set the base URL first."
        case .notAModelList: return "The provider's answer is not a model list."
        case .tooLarge:      return "The provider's answer is too large."
        }
    }
}

/// Stateless loader for a provider's model list.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
// `load` is also @concurrent so its read and parse run off the main actor.
nonisolated enum ModelListLoader {

    static let timeout: TimeInterval = 15
    static let maxBodyBytes = 4 * 1024 * 1024
    static let maxErrorBodyBytes = 64 * 1024
    static let maxModels = 2000
    static let maxIdLength = 200
    static let maxMessageLength = 160

    /// Substrings (case-insensitive) of ids that are not chat/text models.
    static let excludedIdParts = [
        "embed", "tts", "whisper", "dall-e", "moderation",
        "transcribe", "image", "realtime", "audio",
    ]

    // MARK: - Request

    /// Build the list request for `kind`, or nil when `kind` has no list endpoint.
    ///
    /// Fixed-host kinds (OpenAI, Anthropic, Gemini, GLM, OpenRouter) ignore
    /// `baseURL`, so their key is only ever sent to the provider's own host.
    /// Ollama/LM Studio use `baseURL` (their OpenAI-compatible base, default
    /// localhost:11434/v1); Custom requires it.
    /// - Throws: `ModelListError.noEndpoint` for Custom without `baseURL`.
    static func request(kind: ProviderKind, apiKey: String, baseURL: URL?) throws -> URLRequest? {
        guard kind.listsModels else { return nil }
        var request: URLRequest
        switch kind {
        case .openAI:
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey)
        case .glm, .openRouter:
            guard let base = kind.defaultBaseURL else { throw ModelListError.noEndpoint }
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey, baseURL: base)
        case .ollama:
            request = try OpenAIProvider.makeValidationRequest(
                apiKey: apiKey, baseURL: baseURL ?? OllamaProvider.defaultBaseURL)
        case .custom:
            guard let base = baseURL else { throw ModelListError.noEndpoint }
            request = try OpenAIProvider.makeValidationRequest(apiKey: apiKey, baseURL: base)
        case .anthropic:
            request = try AnthropicProvider.makeValidationRequest(apiKey: apiKey)
            addQuery(name: "limit", value: "1000", to: &request)
        case .gemini:
            request = try GeminiProvider.makeValidationRequest(apiKey: apiKey)
            addQuery(name: "pageSize", value: "1000", to: &request)
        default:
            return nil
        }
        if apiKey.isEmpty {
            request.setValue(nil, forHTTPHeaderField: "Authorization")
        }
        request.timeoutInterval = timeout
        return request
    }

    private static func addQuery(name: String, value: String, to request: inout URLRequest) {
        guard let url = request.url,
              var components = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return }
        components.queryItems = (components.queryItems ?? []) + [URLQueryItem(name: name, value: value)]
        if let withQuery = components.url { request.url = withQuery }
    }

    // MARK: - Parse

    /// Parse a list answer into sorted, deduplicated, sanitized model ids.
    ///
    /// Accepts `{"data":[{"id":…}]}` (OpenAI-wire, Anthropic) and
    /// `{"models":[{"name":…, "supportedGenerationMethods":[…]}]}` (Gemini; also
    /// Ollama's native shape). Gemini entries that list methods without
    /// `generateContent` are dropped, and the `models/` prefix is stripped.
    /// - Throws: `ModelListError.notAModelList` when the body is neither shape.
    static func parse(_ data: Data) throws -> [String] {
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw ModelListError.notAModelList
        }
        var raw: [String]
        if let entries = json["data"] as? [[String: Any]] {
            raw = entries.compactMap { $0["id"] as? String }
        } else if let entries = json["models"] as? [[String: Any]] {
            raw = entries.compactMap { entry in
                if let methods = entry["supportedGenerationMethods"] as? [String],
                   !methods.contains("generateContent") {
                    return nil
                }
                guard var name = entry["name"] as? String else { return nil }
                if name.hasPrefix("models/") { name.removeFirst("models/".count) }
                return name
            }
        } else if json["data"] is NSNull || json["models"] is NSNull {
            // An OpenAI-compatible server with nothing installed may answer `"data": null`.
            raw = []
        } else {
            throw ModelListError.notAModelList
        }

        raw = raw.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
        let kept = raw.filter { id in
            guard !id.isEmpty, id.count <= maxIdLength,
                  !id.unicodeScalars.contains(where: { scalar in
                      // Control and format characters (bidi overrides, zero-width)
                      // could make an id look like another one in the menu.
                      switch scalar.properties.generalCategory {
                      case .control, .format, .lineSeparator, .paragraphSeparator: return true
                      default: return false
                      }
                  })
            else { return false }
            let lower = id.lowercased()
            return !excludedIdParts.contains(where: { lower.contains($0) })
        }
        return Array(Set(kept).sorted(by: <).prefix(maxModels))
    }

    // MARK: - Load

    /// Load and parse `kind`'s model list. Returns [] for kinds without a list endpoint.
    ///
    /// - Throws: `ProviderError.httpError` (non-2xx, with a bounded body),
    ///   `ProviderError.transport` (network failure), `ModelListError`
    ///   (no endpoint, too large, not a list), `CancellationError`.
    /// `@concurrent`: with approachable concurrency a plain nonisolated async
    /// function runs on the caller's actor; this keeps the byte read and the
    /// JSON parse off the main actor when the Settings UI calls it.
    @concurrent
    static func load(
        kind: ProviderKind,
        apiKey: String,
        baseURL: URL?,
        session: URLSession = URLSession(configuration: .ephemeral)
    ) async throws -> [String] {
        guard let request = try request(kind: kind, apiKey: apiKey, baseURL: baseURL) else { return [] }
        do {
            let (bytes, response) = try await session.bytes(for: request, delegate: SameOriginRedirectGuard())
            guard let http = response as? HTTPURLResponse else {
                throw ProviderError.transport("Non-HTTP response")
            }
            guard (200..<300).contains(http.statusCode) else {
                let body = try await read(bytes, limit: maxErrorBodyBytes, refuseOverLimit: false)
                throw ProviderError.httpError(statusCode: http.statusCode,
                                              body: String(decoding: body, as: UTF8.self))
            }
            if response.expectedContentLength > Int64(maxBodyBytes) { throw ModelListError.tooLarge }
            let body = try await read(bytes, limit: maxBodyBytes, refuseOverLimit: true)
            return try parse(body)
        } catch let error as URLError {
            if error.code == .cancelled { throw CancellationError() }
            throw ProviderError.transport(error.localizedDescription)
        }
    }

    /// Read at most `limit` bytes. Over the limit: throw `tooLarge` when
    /// `refuseOverLimit`, else stop and return what was read.
    private static func read(
        _ bytes: URLSession.AsyncBytes, limit: Int, refuseOverLimit: Bool
    ) async throws -> Data {
        var data = Data()
        for try await byte in bytes {
            if data.count >= limit {
                if refuseOverLimit { throw ModelListError.tooLarge }
                break
            }
            data.append(byte)
        }
        return data
    }

    // MARK: - Redirect guard

    /// True when `a` and `b` share scheme, host (case-insensitive) and
    /// effective port (80/443 when absent).
    static func isSameOrigin(_ a: URL, _ b: URL) -> Bool {
        guard let schemeA = a.scheme?.lowercased(), let schemeB = b.scheme?.lowercased(),
              let hostA = a.host?.lowercased(), let hostB = b.host?.lowercased()
        else { return false }
        return schemeA == schemeB && hostA == hostB
            && effectivePort(a, scheme: schemeA) == effectivePort(b, scheme: schemeB)
    }

    private static func effectivePort(_ url: URL, scheme: String) -> Int? {
        if let port = url.port { return port }
        switch scheme {
        case "http":  return 80
        case "https": return 443
        default:      return nil
        }
    }

    // MARK: - Caption

    /// A short, key-free caption for a load error (≤ 160 characters).
    static func message(for error: Error, apiKey: String) -> String {
        var text: String
        switch error {
        case ProviderError.httpError(let status, let body):
            let snippet = errorSnippet(body ?? "")
            text = snippet.isEmpty
                ? "The provider answered HTTP \(status)."
                : "The provider answered \(status): \(snippet)"
        case ProviderError.transport(let detail):
            text = "Could not reach the provider: \(detail)"
        case ModelListError.notAModelList, ModelListError.tooLarge:
            text = "The provider's answer is not a model list."
        default:
            text = error.localizedDescription
        }
        if !apiKey.isEmpty {
            text = text.replacingOccurrences(of: apiKey, with: "[API key]")
        }
        if text.count > maxMessageLength {
            text = String(text.prefix(maxMessageLength - 1)) + "…"
        }
        return text
    }

    /// The most useful part of an error body: JSON `error.message`, `error`
    /// (string) or `message`, else the raw text; whitespace collapsed.
    private static func errorSnippet(_ body: String) -> String {
        var snippet = body
        if let json = try? JSONSerialization.jsonObject(with: Data(body.utf8)) as? [String: Any] {
            if let message = (json["error"] as? [String: Any])?["message"] as? String {
                snippet = message
            } else if let message = json["error"] as? String {
                snippet = message
            } else if let message = json["message"] as? String {
                snippet = message
            }
        }
        return snippet
            .components(separatedBy: .whitespacesAndNewlines)
            .filter { !$0.isEmpty }
            .joined(separator: " ")
    }
}

/// Task delegate that refuses cross-origin redirects: a refused redirect hands
/// the 3xx back as the response, which `load` reports as an HTTP error.
// nonisolated: called on URLSession's delegate queue, not the main actor.
nonisolated private final class SameOriginRedirectGuard: NSObject, URLSessionTaskDelegate, Sendable {
    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping @Sendable (URLRequest?) -> Void
    ) {
        guard let origin = task.originalRequest?.url, let target = request.url,
              ModelListLoader.isSameOrigin(origin, target)
        else {
            completionHandler(nil)
            return
        }
        completionHandler(request)
    }
}
