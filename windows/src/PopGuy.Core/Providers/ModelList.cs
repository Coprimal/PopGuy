using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PopGuy.Core.Actions;

namespace PopGuy.Core.Providers;

// The Settings "Load models" core: ports of ModelListLoader.swift (stateless loader) and ModelListStore.swift (the
// shared in-memory lists). The list and error text come from user-configured, untrusted endpoints for Custom/Ollama:
// 15 s total timeout, body capped at 4 MB (refused, not truncated), no redirects (ProviderHttp), ids sanitized to plain
// strings, error captions capped and never carrying the API key.

/// <summary>The case of a <see cref="ModelListError"/>.</summary>
public enum ModelListErrorKind { NoEndpoint, NotAModelList }

/// <summary>A model-list failure that is not a network or HTTP error (ModelListError.swift).</summary>
public sealed class ModelListError : Exception
{
    private ModelListError(ModelListErrorKind kind, string message) : base(message) => Kind = kind;

    public ModelListErrorKind Kind { get; }

    /// <summary>The provider has no endpoint to call (Custom without an http(s) base URL).</summary>
    public static ModelListError NoEndpoint() => new(ModelListErrorKind.NoEndpoint, "Set the base URL first.");

    /// <summary>The answer is not JSON, or has neither a <c>data</c> nor a <c>models</c> list.</summary>
    public static ModelListError NotAModelList() =>
        new(ModelListErrorKind.NotAModelList, "The provider's answer is not a model list.");
}

/// <summary>Lists the models a provider offers through its official list endpoint (stateless).</summary>
public static class ModelListLoader
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    public const int MaxBodyBytes = 4 * 1024 * 1024;
    public const int MaxModels = 2000;
    public const int MaxIdLength = 200;
    public const int MaxMessageLength = 160;

    /// <summary>Substrings (case-insensitive) of ids that are not chat/text models.</summary>
    private static readonly string[] ExcludedIdParts =
        ["embed", "tts", "whisper", "dall-e", "moderation", "transcribe", "image", "realtime", "audio"];

    // The first "message" string of a cut JSON body, up to its closing quote or the end of the text.
    private static readonly Regex CutMessage = new(@"""message""\s*:\s*""((?:[^""\\]|\\.)*)");

    /// <summary>
    /// The list request for <paramref name="kind"/>, or null when it has no list endpoint. Fixed-host kinds (OpenAI,
    /// Anthropic, Gemini, GLM, OpenRouter) ignore <paramref name="baseUrl"/>, so their key only goes to the provider's own
    /// host. Ollama/LM Studio use it (else the default local base); Custom requires it. Authorization only with a key.
    /// </summary>
    /// <exception cref="ModelListError">NoEndpoint for Custom without an http(s) base URL.</exception>
    public static HttpRequestMessage? Request(ProviderKind kind, string apiKey, string? baseUrl)
    {
        if (!kind.ListsModels())
            return null;
        switch (kind)
        {
            case ProviderKind.Ollama:
                return ProviderKeyValidator.ModelsRequest(
                    string.IsNullOrWhiteSpace(baseUrl) ? OllamaProvider.DefaultBaseUrl : baseUrl.Trim(), apiKey);
            case ProviderKind.Custom:
                return ProviderKeyValidator.ModelsRequest(CustomEndpoint(baseUrl).AbsoluteUri, apiKey);
            default:
                var request = ProviderKeyValidator.ValidationRequest(kind, apiKey, null)!;
                // One page only: the largest page each API allows.
                if (kind == ProviderKind.Anthropic)
                    request.RequestUri = new Uri($"{request.RequestUri!.AbsoluteUri}?limit=1000");
                else if (kind == ProviderKind.Gemini)
                    request.RequestUri = new Uri($"{request.RequestUri!.AbsoluteUri}?pageSize=1000");
                return request;
        }
    }

    private static Uri CustomEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw ModelListError.NoEndpoint();
        try
        {
            return ProviderValidation.HttpUrl(baseUrl.Trim(), baseUrl);
        }
        catch (ProviderError)
        {
            throw ModelListError.NoEndpoint();
        }
    }

    /// <summary>
    /// Parses a list answer into sorted (ordinal), deduplicated, sanitized model ids. Accepts <c>{"data":[{"id":…}]}</c>
    /// (OpenAI wire, Anthropic) and <c>{"models":[{"name":…, "supportedGenerationMethods":[…]}]}</c> (Gemini; also
    /// Ollama's native shape): Gemini entries whose methods lack <c>generateContent</c> are dropped and the
    /// <c>models/</c> prefix is stripped. <c>"data": null</c> (a server with nothing installed) reads as no models.
    /// </summary>
    /// <exception cref="ModelListError">NotAModelList when the body is neither shape.</exception>
    public static IReadOnlyList<string> Parse(string json)
    {
        List<string> raw;
        try
        {
            using var doc = JsonDocument.Parse(json);
            raw = RawIds(doc.RootElement) ?? throw ModelListError.NotAModelList();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw ModelListError.NotAModelList();
        }
        return raw.Select(id => id.Trim())
            .Where(IsListed)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(MaxModels)
            .ToArray();
    }

    // The raw ids of either shape, [] for a null list, or null when the body is neither shape.
    private static List<string>? RawIds(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (Entries(root, "data") is { } data)
            return data.Select(entry => StringProperty(entry, "id")).OfType<string>().ToList();
        if (Entries(root, "models") is { } models)
            return models.Select(GeminiName).OfType<string>().ToList();
        if (IsNull(root, "data") || IsNull(root, "models"))
            return [];
        return null;
    }

    // The array at `name` when every element is an object (Swift's `as? [[String: Any]]`), else null.
    private static JsonElement[]? Entries(JsonElement root, string name) =>
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            && list.EnumerateArray().All(entry => entry.ValueKind == JsonValueKind.Object)
            ? list.EnumerateArray().ToArray()
            : null;

    private static bool IsNull(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null;

    private static string? StringProperty(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? GeminiName(JsonElement entry)
    {
        if (entry.TryGetProperty("supportedGenerationMethods", out var methods)
            && methods.ValueKind == JsonValueKind.Array
            && methods.EnumerateArray().All(method => method.ValueKind == JsonValueKind.String)
            && !methods.EnumerateArray().Any(method => method.GetString() == "generateContent"))
            return null;
        var name = StringProperty(entry, "name");
        return name is not null && name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;
    }

    private static bool IsListed(string id)
    {
        if (id.Length == 0 || new StringInfo(id).LengthInTextElements > MaxIdLength)
            return false;
        // Control and format characters (bidi overrides, zero-width) could make an id look like another one in the menu.
        foreach (var rune in id.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
        }
        return !ExcludedIdParts.Any(part => id.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Loads and parses <paramref name="kind"/>'s model list; [] for kinds without a list endpoint. Throws
    /// <see cref="ProviderError"/> (Http for a non-2xx answer, Transport for a network failure or the
    /// <paramref name="timeout"/>, UnexpectedResponse over <see cref="MaxBodyBytes"/>), <see cref="ModelListError"/>, or
    /// OperationCanceledException when <paramref name="ct"/> is cancelled.
    /// </summary>
    /// <param name="http">Tests inject a fake handler; the app uses <see cref="ProviderHttp.Shared"/>.</param>
    /// <param name="timeout">The total time allowed (default 15 s).</param>
    public static async Task<IReadOnlyList<string>> LoadAsync(
        ProviderKind kind, string apiKey, string? baseUrl, ProviderHttp? http = null, CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        if (Request(kind, apiKey, baseUrl) is not { } request)
            return [];
        // ProviderHttp treats the cancellation of the token it gets as the caller's (it rethrows, silently): when only
        // the timer fired, report a timeout instead.
        using var timer = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        byte[] body;
        try
        {
            body = await (http ?? ProviderHttp.Shared).SendBytesAsync(request, apiKey, linked.Token, MaxBodyBytes);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw ProviderError.Transport("The request timed out.");
        }
        return Parse(Encoding.UTF8.GetString(body));
    }

    /// <summary>A short, key-free caption for a load error (at most <see cref="MaxMessageLength"/> characters).</summary>
    public static string Message(Exception error, string apiKey)
    {
        var text = error switch
        {
            ProviderError { Kind: ProviderErrorKind.Http } http => HttpCaption(http),
            ProviderError { Kind: ProviderErrorKind.Transport } transport =>
                $"Could not reach the provider: {WithoutPrefix(transport.Message, "Transport error: ")}",
            // SendBytesAsync refuses a body over the cap this way (macOS ModelListError.tooLarge).
            ProviderError { Kind: ProviderErrorKind.UnexpectedResponse } => ModelListError.NotAModelList().Message,
            _ => error.Message,
        };
        if (apiKey.Length > 0)
            text = text.Replace(apiKey, "[API key]", StringComparison.Ordinal);
        var info = new StringInfo(text);
        return info.LengthInTextElements > MaxMessageLength
            ? info.SubstringByTextElements(0, MaxMessageLength - 1) + "…"
            : text;
    }

    // ProviderError.Http keeps only "HTTP {status}: {redacted body, cut at 200 characters}" ("(no body)" when empty).
    private static string HttpCaption(ProviderError error)
    {
        var body = WithoutPrefix(error.Message, $"HTTP {error.StatusCode}: ");
        var snippet = ErrorSnippet(body == "(no body)" ? "" : body);
        return snippet.Length == 0
            ? $"The provider answered HTTP {error.StatusCode}."
            : $"The provider answered {error.StatusCode}: {snippet}";
    }

    private static string WithoutPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : text;

    // The most useful part of an error body: JSON error.message, error (string) or message, else the raw text;
    // whitespace collapsed. A body cut at 200 characters is no longer JSON: its first "message" string (possibly cut
    // too) is used then.
    private static string ErrorSnippet(string body)
    {
        var snippet = body;
        var root = ProviderJson.Parse(body);
        if ((root.Get("error").Get("message").String() ?? root.Get("error").String() ?? root.Get("message").String())
            is { } message)
            snippet = message;
        else if (root is null && CutMessage.Match(body) is { Success: true } cut)
            snippet = cut.Groups[1].Value;
        return string.Join(' ', snippet.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

/// <summary>
/// The "Load models" lists, shared by every Model field of a provider for the app session (ModelListStore.swift):
/// loading once in one action card fills the menu in all of them. Memory only; nothing is written to disk.
/// Thread-safe; <see cref="Changed"/> is raised on the thread that called <see cref="Set"/>.
/// </summary>
public sealed class ModelListCache
{
    public static ModelListCache Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, IReadOnlyList<string>> _lists = new(StringComparer.Ordinal);

    /// <summary>Raised after <see cref="Set"/> with the key whose list changed.</summary>
    public event Action<string>? Changed;

    /// <summary>One list per provider; Ollama and Custom also per (trimmed) base URL, since their host is user-set.</summary>
    public static string Key(ProviderKind kind, string? baseUrl) =>
        kind is ProviderKind.Ollama or ProviderKind.Custom ? $"{kind}|{baseUrl?.Trim()}" : $"{kind}|";

    /// <summary>The loaded list (possibly empty), or null when nothing was loaded for <paramref name="key"/>.</summary>
    public IReadOnlyList<string>? Get(string key)
    {
        lock (_gate)
            return _lists.GetValueOrDefault(key);
    }

    public void Set(string key, IReadOnlyList<string> models)
    {
        var copy = models.ToArray();
        lock (_gate)
            _lists[key] = copy;
        Changed?.Invoke(key);
    }
}
