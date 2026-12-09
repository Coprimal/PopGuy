using PopGuy.Core;
using PopGuy.Core.Actions;
using PopGuy.Core.History;

namespace PopGuy.Tests.Core;

// Contract: history.json (spec-3 §4): a JSON array of HistoryRecord, newest first, ISO-8601 dates, the newest 500 kept.
public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PopGuyTests-" + Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;

    public HistoryStoreTests() => _paths = AppPaths.Resolve(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static HistoryRecord Run(string input, string actionName = "Improve") => new()
    {
        ActionName = actionName,
        ProviderKind = ProviderKind.OpenAi,
        Model = "gpt-6.1-sol",
        SourceAppName = "Notepad",
        DurationMs = 120,
        Success = true,
        Input = input,
        Output = "out",
    };

    [Fact]
    public async Task CapKeepsTheNewest500()
    {
        var store = new HistoryStore(_paths);
        for (var i = 0; i <= HistoryStore.MaxEntries; i++)
            store.Record(Run($"run {i}"), storeFullText: true);
        await store.FlushAsync();

        var reloaded = new HistoryStore(_paths).Records;

        Assert.Equal(500, reloaded.Count);
        Assert.Equal("run 500", reloaded[0].Input);
        Assert.Equal("run 1", reloaded[^1].Input);
    }

    [Fact]
    public async Task RoundTripReadsBackWithIsoDatesAndPreviewOnlyText()
    {
        var store = new HistoryStore(_paths);
        var longInput = string.Join(" ", Enumerable.Range(1, 30).Select(i => $"w{i}"));
        store.Record(Run(longInput), storeFullText: false);
        await store.FlushAsync();

        var json = File.ReadAllText(_paths.HistoryFile);
        Assert.Matches("""
            "timestamp": "\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z"
            """, json);
        var reloaded = Assert.Single(new HistoryStore(_paths).Records);
        Assert.Equal(store.Records[0], reloaded);
        Assert.True(reloaded.Truncated);
        Assert.Equal("w1 w2 w3 w4 w5 w6 w7 w8 w9 w10 w11 w12 … w19 w20 w21 w22 w23 w24 w25 w26 w27 w28 w29 w30", reloaded.Input);
    }

    // History page (spec-3 §5.6): deleting one record and Clear All persist, and each change is announced.
    [Fact]
    public async Task DeleteAndClearAllPersistAndRaiseChanged()
    {
        var store = new HistoryStore(_paths);
        var changes = 0;
        store.Changed += (_, _) => changes++;
        store.Record(Run("first"), storeFullText: true);
        store.Record(Run("second"), storeFullText: true);

        Assert.True(store.Delete(store.Records[1].Id));
        Assert.False(store.Delete(Guid.NewGuid()));
        await store.FlushAsync();
        Assert.Equal("second", Assert.Single(new HistoryStore(_paths).Records).Input);

        store.ClearAll();
        await store.FlushAsync();
        Assert.Empty(new HistoryStore(_paths).Records);
        Assert.Equal(4, changes);
    }

    [Fact]
    public async Task QueryFiltersByActionAndSearchNewestFirst()
    {
        var store = new HistoryStore(_paths);
        store.Record(Run("the quick brown fox"), storeFullText: true);
        store.Record(Run("quick fix", "Translate"), storeFullText: true);
        store.Record(Run("lazy dog"), storeFullText: true);
        store.Record(Run("Quiet Box"), storeFullText: true);

        Assert.Equal(["Quiet Box", "the quick brown fox"], store.Query("Improve", "qbx").Select(r => r.Input));
        Assert.Equal(4, store.Query(null, "  ").Count);
        Assert.Equal(["quick fix"], store.Query("Translate", "").Select(r => r.Input));
        // The background save must finish before Dispose deletes the folder (Windows keeps the open temp file).
        await store.FlushAsync();
    }

    // Follow-up turns (macOS HistoryStoreTests, file format): files written before Follow-up have no followUps key.
    [Fact]
    public void FileWithoutFollowUpsLoadsEveryRecord()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.HistoryFile)!);
        File.WriteAllText(_paths.HistoryFile, $$"""
            [
              {"id":"{{Guid.NewGuid()}}","timestamp":"2026-10-01T12:00:00Z","actionName":"Improve",
               "providerKind":"anthropic","model":"claude-sonnet-4-6","sourceBundleID":"notepad.exe",
               "sourceAppName":"Notepad","durationMs":120,"success":true,"input":"a","output":"b","truncated":false},
              {"id":"{{Guid.NewGuid()}}","timestamp":"2026-10-01T11:00:00Z","actionName":"Translate",
               "providerKind":"deepl","model":"default","durationMs":80,"success":false,
               "errorMessage":"Quota exceeded","input":"c","output":"","truncated":false}
            ]
            """);

        var records = new HistoryStore(_paths).Records;

        Assert.Equal(["Improve", "Translate"], records.Select(r => r.ActionName));
        Assert.All(records, r => Assert.Null(r.FollowUps));
    }

    [Fact]
    public async Task AppendedFollowUpTurnSurvivesAReload()
    {
        var store = new HistoryStore(_paths);
        var id = store.Record(Run("world"), storeFullText: true);
        // Whole seconds: the file stores ISO-8601 dates without fractions.
        var turn = new FollowUpTurn
        {
            Instruction = "make it formal",
            Input = "world",
            Output = "Greetings.",
            ProviderKind = ProviderKind.Anthropic,
            Model = "claude-sonnet-4-6",
            Success = true,
            Timestamp = new DateTime(2027, 1, 15, 8, 0, 0, DateTimeKind.Utc),
        };
        store.AppendFollowUp(id, turn, storeFullText: true);
        await store.FlushAsync();

        var reloaded = Assert.Single(new HistoryStore(_paths).Records);

        // HistoryRecord compares FollowUps by reference: compare the turn itself (a record of plain values).
        Assert.Equal(id, reloaded.Id);
        Assert.Equal(turn, Assert.Single(reloaded.FollowUps!));
        Assert.False(reloaded.Truncated);
    }

    [Fact]
    public async Task PreviewOnlyHistoryShortensALongFollowUpInstructionAndFlagsTruncated()
    {
        var store = new HistoryStore(_paths);
        var id = store.Record(Run("short input"), storeFullText: false);
        var longInstruction = string.Join(" ", Enumerable.Range(1, 60).Select(i => $"word{i}"));
        Assert.False(store.Records[0].Truncated);

        store.AppendFollowUp(id, new FollowUpTurn
        {
            Instruction = longInstruction,
            Input = "short input",
            Output = "short output",
            ProviderKind = ProviderKind.Anthropic,
            Model = "claude-sonnet-4-6",
            Success = true,
        }, storeFullText: false);
        await store.FlushAsync();

        var record = Assert.Single(store.Records);
        var stored = Assert.Single(record.FollowUps!).Instruction!;
        Assert.Contains(" … ", stored);
        Assert.True(stored.Length < longInstruction.Length);
        Assert.True(record.Truncated);
    }

    // Fuzzy subsequence (macOS HistoryView.fuzzyMatches): in order, case-insensitive, whitespace in the query ignored.
    [Theory]
    [InlineData("q B f", true)]
    [InlineData("fbq", false)]
    [InlineData("quickk", false)]
    public void SearchMatchesSubsequences(string query, bool expected) =>
        Assert.Equal(expected, HistorySearch.Matches(query, "The Quick Brown Fox"));
}
