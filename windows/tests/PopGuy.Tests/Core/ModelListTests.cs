using System.Net;
using PopGuy.Core.Actions;
using PopGuy.Core.Providers;
using PopGuy.Tests.Support;

namespace PopGuy.Tests.Core;

// Contract: the "Load models" core (ModelListLoaderTests.swift, ModelListStoreTests.swift). The list request per
// provider (host, query, auth; fixed hosts ignore a caller URL), list parsing and filtering, key-free error captions,
// a timeout reported as a transport error (not a silent cancel), and the shared cache keyed by base URL. Offline.
public sealed class ModelListTests
{
    private const string Key = "pg-test-7f3a9c1e5b2d";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Never answers: the request waits until its token is cancelled.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    // MARK: - (a) Request per provider

    [Theory]
    [InlineData(ProviderKind.OpenAi, null, Key, "https://api.openai.com/v1/models", "Authorization", $"Bearer {Key}")]
    [InlineData(ProviderKind.Glm, "https://evil.example.net/v4", Key, "https://api.z.ai/api/paas/v4/models", "Authorization", $"Bearer {Key}")]
    [InlineData(ProviderKind.Anthropic, null, Key, "https://api.anthropic.com/v1/models?limit=1000", "x-api-key", Key)]
    [InlineData(ProviderKind.Gemini, "https://some.other.host/v1", Key, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", "x-goog-api-key", Key)]
    [InlineData(ProviderKind.Ollama, null, "", "http://localhost:11434/v1/models", null, null)]
    [InlineData(ProviderKind.Ollama, " http://192.168.1.5:1234/v1/ ", "", "http://192.168.1.5:1234/v1/models", null, null)]
    [InlineData(ProviderKind.Custom, "https://my-llm.example.com/v1", "", "https://my-llm.example.com/v1/models", null, null)]
    [InlineData(ProviderKind.Custom, "https://my-llm.example.com/v1/", Key, "https://my-llm.example.com/v1/models", "Authorization", $"Bearer {Key}")]
    public void RequestTargetsTheListEndpointWithTheRightAuth(
        ProviderKind kind, string? baseUrl, string apiKey, string expectedUrl, string? header, string? headerValue)
    {
        using var request = ModelListLoader.Request(kind, apiKey, baseUrl)!;

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(expectedUrl, request.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain(Key, request.RequestUri.AbsoluteUri);
        if (header is null)
            Assert.False(request.Headers.Contains("Authorization"));
        else
            Assert.Equal(headerValue, request.Headers.GetValues(header).Single());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("ftp://my-llm.example.com/v1")]
    public void CustomWithoutAnHttpEndpointThrowsNoEndpoint(string? baseUrl)
    {
        var error = Assert.Throws<ModelListError>(() => ModelListLoader.Request(ProviderKind.Custom, Key, baseUrl));
        Assert.Equal(ModelListErrorKind.NoEndpoint, error.Kind);
        Assert.Null(ModelListLoader.Request(ProviderKind.DeepL, Key, null));
    }

    // MARK: - (b) Parse

    [Theory]
    // OpenAI wire: trimmed, embed/tts/whisper dropped, empty, control and bidi-override ids dropped, deduped, sorted.
    [InlineData("""
        {"data":[{"id":"gpt-b"},{"id":"text-embedding-3-small"},{"id":"gpt-a"},{"id":"tts-1"},{"id":"whisper-1"},
                 {"id":""},{"id":"  "},{"id":"gpt-b"},{"id":" gpt-c "},{"id":"bad\u0007id"},{"id":"gpt‮-a"},
                 {"id":"B-upper"}]}
        """, "B-upper,gpt-a,gpt-b,gpt-c")]
    // Gemini: only generateContent models, "models/" stripped; an entry without methods (Ollama native) is kept.
    [InlineData("""
        {"models":[
          {"name":"models/gemini-pro","supportedGenerationMethods":["generateContent","countTokens"]},
          {"name":"models/aqa","supportedGenerationMethods":["generateAnswer"]},
          {"name":"models/gemini-flash","supportedGenerationMethods":["generateContent"]},
          {"name":"llama3"}]}
        """, "gemini-flash,gemini-pro,llama3")]
    [InlineData("""{"data":[]}""", "")]
    [InlineData("""{"object":"list","data":null}""", "")]
    public void ParseSanitizesFiltersAndSorts(string json, string expected)
    {
        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), ModelListLoader.Parse(json));
    }

    [Theory]
    [InlineData("<html><body>Login</body></html>")]
    [InlineData("""{"object":"list"}""")]
    public void ParseRefusesAnAnswerThatIsNotAList(string body)
    {
        var error = Assert.Throws<ModelListError>(() => ModelListLoader.Parse(body));
        Assert.Equal(ModelListErrorKind.NotAModelList, error.Kind);
    }

    // MARK: - (c) Load + key never in the caption

    [Fact]
    public async Task LoadReturnsTheListAndA401CaptionNeverShowsTheKey()
    {
        var ok = new FakeHttpHandler(HttpStatusCode.OK, """{"data":[{"id":"m-2"},{"id":"m-1"}]}""");
        var models = await ModelListLoader.LoadAsync(
            ProviderKind.Custom, Key, "https://my-llm.example.com/v1", new ProviderHttp(ok), Token);
        Assert.Equal(["m-1", "m-2"], models);

        var denied = new FakeHttpHandler(
            HttpStatusCode.Unauthorized, $$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}."}}""");
        var error = await Assert.ThrowsAsync<ProviderError>(() => ModelListLoader.LoadAsync(
            ProviderKind.Custom, Key, "https://my-llm.example.com/v1", new ProviderHttp(denied), Token));
        var message = ModelListLoader.Message(error, Key);
        Assert.StartsWith("The provider answered 401: Incorrect API key provided:", message);
        Assert.DoesNotContain(Key, message);
    }

    [Fact]
    public void MessageMapsEachErrorToAShortKeyFreeCaption()
    {
        (Exception Error, string Caption)[] cases =
        [
            (ProviderError.Http(500, null), "The provider answered HTTP 500."),
            (ProviderError.Http(404, """{"error":"Not   found"}"""), "The provider answered 404: Not found"),
            // A pretty-printed body over ProviderError's 200-character cut: the message is still pulled out.
            (ProviderError.Http(401, $$"""
                {
                    "error": {
                        "message": "Your API key is invalid.",
                        "type": "invalid_request_error",
                        "param": null,
                        "code": "invalid_api_key",
                        "details": "{{new string('d', 200)}}"
                    }
                }
                """), "The provider answered 401: Your API key is invalid."),
            (ProviderError.Transport($"refused for {Key}"), "Could not reach the provider: refused for [API key]"),
            (ProviderError.UnexpectedResponse("The response is too large."), "The provider's answer is not a model list."),
            (ModelListError.NoEndpoint(), "Set the base URL first."),
        ];
        foreach (var (error, caption) in cases)
            Assert.Equal(caption, ModelListLoader.Message(error, Key));

        var longCaption = ModelListLoader.Message(ProviderError.Http(500, new string('x', 300)), Key);
        Assert.Equal(160, longCaption.Length);
        Assert.EndsWith("…", longCaption);
    }

    // MARK: - (d) Timeout vs cancel

    [Fact]
    public async Task ATimeoutIsATransportErrorAndACallerCancelIsACancel()
    {
        var http = new ProviderHttp(new HangingHandler());

        var error = await Assert.ThrowsAsync<ProviderError>(() => ModelListLoader.LoadAsync(
            ProviderKind.Custom, "", "https://slow.example.com/v1", http, Token, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(ProviderErrorKind.Transport, error.Kind);
        Assert.Equal("Could not reach the provider: The request timed out.", ModelListLoader.Message(error, ""));

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelListLoader.LoadAsync(
            ProviderKind.Custom, "", "https://slow.example.com/v1", http, cancel.Token, TimeSpan.FromMinutes(1)));
    }

    // MARK: - (e) Cache

    [Fact]
    public void CacheKeepsOneListPerBaseUrlAndRaisesChanged()
    {
        var cache = new ModelListCache();
        var keyA = ModelListCache.Key(ProviderKind.Custom, "https://a.example.com/v1");
        var keyB = ModelListCache.Key(ProviderKind.Custom, "https://b.example.com/v1");
        Assert.NotEqual(keyA, keyB);
        Assert.Equal(keyA, ModelListCache.Key(ProviderKind.Custom, " https://a.example.com/v1 "));
        Assert.Equal(ModelListCache.Key(ProviderKind.OpenAi, null), ModelListCache.Key(ProviderKind.OpenAi, "https://x.example.com"));

        var changed = new List<string>();
        cache.Changed += changed.Add;
        cache.Set(keyA, ["a-1"]);
        cache.Set(keyB, []);

        Assert.Equal([keyA, keyB], changed);
        Assert.Equal(["a-1"], cache.Get(keyA));
        Assert.Empty(cache.Get(keyB)!);
        Assert.Null(cache.Get(ModelListCache.Key(ProviderKind.Custom, "https://c.example.com/v1")));
    }
}
