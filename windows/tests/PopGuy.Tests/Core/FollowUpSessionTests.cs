using System.Runtime.CompilerServices;
using PopGuy.Core;
using PopGuy.Core.Actions;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.History;
using PopGuy.Core.Providers;
using PopGuy.Core.Settings;
using PopGuy.Core.Toolbar;

namespace PopGuy.Tests.Core;

// FollowUpSession (macOS FollowUpSessionTests.swift) driven by a scripted provider through the real ActionEngine: which
// text an action button runs on, how a failed run is shown, the close/pin rules, and a typed instruction sent as the
// engine's literal prompt (never token-expanded, no selection guard).
public sealed class FollowUpSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PopGuyTests-" + Guid.NewGuid().ToString("N"));
    private readonly HistoryStore _history;

    public FollowUpSessionTests() => _history = new HistoryStore(AppPaths.Resolve(_root));

    public void Dispose()
    {
        _history.FlushAsync().Wait();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>Answers each call with the next step: a full text, or an error thrown on the first read.</summary>
    private sealed class ScriptedProvider(params object[] steps) : IProvider
    {
        /// <summary>The system prompt and input of every call, in order.</summary>
        public List<(string? SystemPrompt, string Input)> Calls { get; } = [];

        public async IAsyncEnumerable<string> StreamAsync(
            string? systemPrompt, string input, string model, ProviderOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var step = steps[Calls.Count];
            Calls.Add((systemPrompt, input));
            await Task.Yield();
            if (step is Exception error)
                throw error;
            yield return (string)step;
        }
    }

    // A frozen clock: every chunk arrives inside one throttle interval.
    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
    }

    private static readonly FollowUpSeed Seed = new("the selection", "first result", "Improve") { IsDiffCapable = true };

    private static readonly ActionIdentifier Shorten = ActionIdentifier.Builtin(ActionKind.Shorten);

    private FollowUpSession Session(IProvider provider)
    {
        var factory = new ProviderFactory();
        factory.Register(ProviderKind.OpenAi, _ => provider);
        var settings = new AppSettings();
        return new FollowUpSession(
            Seed, new ActionEngine(factory, _ => "pg-test-key"), _history, () => settings, new FrozenClock());
    }

    [Fact]
    public async Task ActionButtonRunsOnTheLastAiResponseAsInputAndBaseline()
    {
        var provider = new ScriptedProvider("second result", "third result");
        var session = Session(provider);

        await session.RunAsync(Shorten);
        await session.RunAsync(Shorten);

        Assert.Equal(2, provider.Calls.Count);
        Assert.Equal("first result", provider.Calls[0].Input); // the seed's result, not the selection
        Assert.Equal("second result", provider.Calls[1].Input);
        Assert.Equal("second result", session.Messages[^1].Baseline);
        Assert.Equal("third result", session.LatestResult);
    }

    [Fact]
    public async Task FailedRunAddsAnErrorMessageAndKeepsTheEarlierOnes()
    {
        var provider = new ScriptedProvider("second result", ProviderError.Http(401, "invalid key"));
        var session = Session(provider);
        await session.RunAsync(Shorten);

        await session.SendAsync("make it formal");

        Assert.Equal(2, provider.Calls.Count);
        Assert.Equal(
            ["first result", "Shorten", "second result", "make it formal", "HTTP 401: invalid key"],
            session.Messages.Select(m => m.Text));
        Assert.True(session.Messages[^1].IsError);
        Assert.False(session.IsRunning);
        // The error never becomes the next turn's input.
        Assert.Equal("second result", session.LatestResult);
    }

    // Diagnostics (macOS FollowUpRunner): a failed request logs one content-free line, never the response body; a
    // cancellation logs nothing.
    [Fact]
    public async Task FailedRequestLogsOneContentFreeLineAndCancellationNone()
    {
        var lines = new List<string>();
        var settings = new AppSettings();
        var provider = new ScriptedProvider(ProviderError.Http(401, "invalid key sk-secret"), new OperationCanceledException());
        var factory = new ProviderFactory();
        factory.Register(ProviderKind.OpenAi, _ => provider);
        var session = new FollowUpSession(
            Seed, new ActionEngine(factory, _ => "pg-test-key"), _history, () => settings, new FrozenClock())
        {
            Log = lines.Add,
        };

        await session.RunAsync(Shorten);
        await session.RunAsync(Shorten);

        Assert.Equal(2, provider.Calls.Count); // the cancelled run did reach the provider
        var line = Assert.Single(lines);
        Assert.Equal(
            $"followup: request failed, provider=openai model={DiagnosticsFormat.SafeModel(settings.ShortenConfig.Model)}, httpError 401",
            line);
        Assert.Equal(line, DiagnosticsFormat.Scrub(line));
    }

    [Fact]
    public void UnpinnedCloseAsksFirstAndPinnedCloseButtonClosesDirectly()
    {
        var session = Session(new ScriptedProvider());

        Assert.False(session.RequestClose(FollowUpCloseTrigger.Escape));
        Assert.Equal(FollowUpCloseState.Confirming, session.CloseState);
        Assert.False(session.Confirm(FollowUpCloseChoice.Keep));
        Assert.Equal(FollowUpCloseState.Open, session.CloseState);

        session.IsPinned = true;
        Assert.False(session.RequestClose(FollowUpCloseTrigger.ClickOutside));
        Assert.Equal(FollowUpCloseState.Open, session.CloseState);
        Assert.True(session.RequestClose(FollowUpCloseTrigger.CloseButton));
        Assert.Equal(FollowUpCloseState.Open, session.CloseState);
    }

    // macOS parity: a new selection elsewhere confirms on an unpinned window, and leaves a pinned one as it is.
    [Fact]
    public void NewSelectionConfirmsWhenUnpinnedAndIsIgnoredWhenPinned()
    {
        var unpinned = Session(new ScriptedProvider());
        Assert.False(unpinned.RequestClose(FollowUpCloseTrigger.NewSelection));
        Assert.Equal(FollowUpCloseState.Confirming, unpinned.CloseState);

        var pinned = Session(new ScriptedProvider());
        pinned.IsPinned = true;
        Assert.False(pinned.RequestClose(FollowUpCloseTrigger.NewSelection));
        Assert.Equal(FollowUpCloseState.Open, pinned.CloseState);
    }

    // A finished Put back closes an unpinned window at once (no confirmation), and leaves a pinned one as it is.
    [Fact]
    public void PutBackClosesAtOnceWhenUnpinnedAndIsIgnoredWhenPinned()
    {
        var unpinned = Session(new ScriptedProvider());
        Assert.True(unpinned.RequestClose(FollowUpCloseTrigger.PutBack));
        Assert.Equal(FollowUpCloseState.Open, unpinned.CloseState);

        var pinned = Session(new ScriptedProvider());
        pinned.IsPinned = true;
        Assert.False(pinned.RequestClose(FollowUpCloseTrigger.PutBack));
        Assert.Equal(FollowUpCloseState.Open, pinned.CloseState);
    }

    // ActionRequest.LiteralPrompt: a "{{text}}" typed in the instruction reaches the provider as written, with no
    // expansion and no custom selection guard; the input is the latest result in one tagged block.
    [Fact]
    public async Task TypedInstructionWithATextTokenReachesTheProviderLiterally()
    {
        var provider = new ScriptedProvider("done");
        var session = Session(provider);

        await session.SendAsync("Wrap {{text}} in quotes");

        var (systemPrompt, input) = Assert.Single(provider.Calls);
        Assert.NotNull(systemPrompt);
        Assert.Contains("\n\nInstruction: Wrap {{text}} in quotes", systemPrompt);
        Assert.DoesNotContain("first result", systemPrompt);
        Assert.DoesNotContain("The user's message is the text the user selected", systemPrompt);
        Assert.Equal("<selected_text>\nfirst result\n</selected_text>", input);
        Assert.Equal("done", session.LatestResult);
    }
}
