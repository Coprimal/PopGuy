using System.Text.Json;
using PopGuy.Core.Providers;

namespace PopGuy.Core.Dictionaries;

/// <summary>
/// Definitions from Wiktionary in many languages through freedictionaryapi.com (macOS FreeDictionaryAPIProvider.swift,
/// spec-4 §3.5), with Wiktionary's translations of the English entries for any other definition language. Not the
/// pronunciation API (api.dictionaryapi.dev, see DictionaryAudioEngine): this source has no audio.
/// <list type="bullet">
/// <item><c>GET https://freedictionaryapi.com/api/v1/entries/&lt;language&gt;/&lt;term&gt;[?translations=true]</c>,
/// each an escaped path segment. A source language S: <c>/S/</c>, with translations when the definition language D
/// differs. Auto source and D other than English: <c>/D/</c>, and only when that finds nothing,
/// <c>/en/?translations=true</c>. Otherwise <c>/en/</c>.</item>
/// <item>Reads <c>{word, entries: [{language: {code, name}, partOfSpeech, pronunciations: [{text, tags}],
/// senses: [{definition, examples, synonyms, translations, subsenses: [{translations}]}], synonyms}]}</c> leniently: a
/// value of another shape reads as absent. No entries is NotFound (the API answers 200 with none for an unknown
/// word).</item>
/// <item>A sense whose translations (its own, then its subsenses') include D words reads "words — definition"; a sense
/// without keeps its English definition. Plain text only: the JSON is untrusted.</item>
/// </list>
/// </summary>
public sealed class FreeDictionaryProvider(ProviderHttp? http = null) : IDictionaryProvider
{
    private const string BaseUrl = "https://freedictionaryapi.com/api/v1/entries";
    private const string SourceName = "Free Dictionary API";
    private const string English = "en";

    private readonly ProviderHttp _http = http ?? ProviderHttp.Shared;

    public async Task<DictionaryEntry> LookupAsync(
        string term, string? sourceLanguage, string? definitionLanguage, CancellationToken ct)
    {
        var trimmed = term.Trim();
        if (trimmed.Length == 0)
            throw DictionaryLookupException.NotFound();
        var source = sourceLanguage?.Trim() is { Length: > 0 } s ? s : null;
        var definition = definitionLanguage?.Trim() is { Length: > 0 } d ? d : null;

        if (source is not null)
        {
            var translate = definition is not null && !SameLanguage(definition, source);
            return await FetchAsync(trimmed, source, translate ? definition : null, ct);
        }
        if (definition is not null && !SameLanguage(definition, English))
        {
            try
            {
                return await FetchAsync(trimmed, definition, null, ct);
            }
            catch (DictionaryLookupException error) when (error.Kind == DictionaryLookupErrorKind.NotFound)
            {
                return await FetchAsync(trimmed, English, definition, ct);
            }
        }
        return await FetchAsync(trimmed, English, null, ct);
    }

    /// <summary>The entry from <c>/language/term</c>; with <paramref name="translationLanguage"/>, its translations into it.</summary>
    private async Task<DictionaryEntry> FetchAsync(
        string term, string language, string? translationLanguage, CancellationToken ct)
    {
        var url = new Uri($"{BaseUrl}/{Uri.EscapeDataString(language)}/{Uri.EscapeDataString(term)}"
            + (translationLanguage is null ? "" : "?translations=true"));
        JsonElement? root = await DictionaryHttp.GetObjectAsync(_http, url, rateLimited: true, ct);

        var entries = root.Get("entries").Items().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => MapEntry(e, translationLanguage)).ToList();
        if (entries.Count == 0)
            throw DictionaryLookupException.NotFound();
        return new DictionaryEntry(root.Get("word").String() ?? term, entries, SourceName);
    }

    private static bool SameLanguage(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static LexicalEntry MapEntry(JsonElement? entry, string? translationLanguage)
    {
        var pronunciations = entry.Get("pronunciations").Items()
            .Select(p => (Text: ((JsonElement?)p).Get("text").String(), Tags: ((JsonElement?)p).Get("tags").Strings()))
            .Where(p => !string.IsNullOrEmpty(p.Text))
            .Select(p => new Pronunciation(p.Text!, p.Tags))
            .ToList();

        var entrySynonyms = entry.Get("synonyms").Strings();
        var senses = entry.Get("senses").Items()
            .Select(s => (JsonElement?)s)
            .Where(s => !string.IsNullOrEmpty(s.Get("definition").String()))
            .Select(s => new Sense(
                Translated(s, s.Get("definition").String()!, translationLanguage), s.Get("examples").Strings(),
                [.. s.Get("synonyms").Strings(), .. entrySynonyms]))
            .ToList();

        var language = entry.Get("language");
        return new LexicalEntry(
            language.Get("name").String() ?? language.Get("code").String(), entry.Get("partOfSpeech").String(),
            pronunciations, senses, AudioUrl: null);
    }

    /// <summary>"w1, w2 — definition" from the sense's (then its subsenses') words in <paramref name="language"/>,
    /// each once; the definition unchanged when there are none.</summary>
    private static string Translated(JsonElement? sense, string definition, string? language)
    {
        if (language is null)
            return definition;
        var words = sense.Get("translations").Items()
            .Concat(sense.Get("subsenses").Items().SelectMany(sub => ((JsonElement?)sub).Get("translations").Items()))
            .Select(t => (JsonElement?)t)
            .Where(t => t.Get("language").Get("code").String() is { } code && SameLanguage(code, language))
            .Select(t => t.Get("word").String()?.Trim())
            .OfType<string>().Where(w => w.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return words.Count == 0 ? definition : $"{string.Join(", ", words)} \u2014 {definition}";
    }
}
