// ModelSearch.swift
// PopGuy — ProviderLayer
//
// Filters a "Load models" list by the text typed in the Settings model picker's
// search field: fuzzy, case-insensitive and ranked. Every whitespace-separated
// word of the query must match the id. A word found whole in the id ranks above
// one whose letters are only scattered through it (fzf style), a whole word that
// starts or ends at a segment edge ("/", "-", ".", ":", "_") ranks higher still.
// Ties go to the shorter id ("gpt-4o" before "gpt-4o-mini"), then keep the
// list's order. Mirrors windows/src/PopGuy.Core/Providers/ModelSearch.cs.
//
// Isolation: nonisolated — pure functions.

nonisolated enum ModelSearch {
    private static let exact = 1000
    private static let substring = 300
    private static let startsSegment = 100
    private static let endsSegment = 50
    private static let scattered = 100
    private static let consecutive = 5
    private static let boundary = 10

    private static let separators: Set<Unicode.Scalar> = ["/", "-", ".", ":", "_", " ", "@"]

    /// The ids matching `query`, best first; an empty query returns `models` unchanged.
    static func filter(_ models: [String], query: String) -> [String] {
        let words = query.lowercased().split(whereSeparator: \.isWhitespace).map { Array($0.unicodeScalars) }
        guard !words.isEmpty else { return models }
        var hits: [(index: Int, score: Int, length: Int)] = []
        for (index, id) in models.enumerated() {
            let lowered = Array(id.lowercased().unicodeScalars)
            var total = 0
            var matched = true
            for word in words {
                guard let score = score(word, in: lowered) else {
                    matched = false
                    break
                }
                total += score
            }
            if matched { hits.append((index, total, lowered.count)) }
        }
        hits.sort {
            if $0.score != $1.score { return $0.score > $1.score }
            if $0.length != $1.length { return $0.length < $1.length }
            return $0.index < $1.index
        }
        return hits.map { models[$0.index] }
    }

    /// The best score of `word` in `id`, or nil when its letters do not all appear in order.
    private static func score(_ word: [Unicode.Scalar], in id: [Unicode.Scalar]) -> Int? {
        let n = word.count, m = id.count
        guard n > 0, n <= m else { return nil }
        if word == id { return exact }

        var best: Int?
        for start in 0...(m - n) where id[start..<start + n].elementsEqual(word) {
            var score = substring
            if startsBoundary(id, start) { score += startsSegment }
            if start + n == m || separators.contains(id[start + n]) { score += endsSegment }
            best = max(best ?? score, score)
        }
        if let best { return best }

        for start in 0..<m where id[start] == word[0] {
            // A later start cannot match when this one runs out of letters.
            guard let score = scatteredScore(word, in: id, from: start) else { break }
            best = max(best ?? score, score)
        }
        // A scattered match never outranks a whole one.
        return best.map { min($0, substring - 1) }
    }

    /// Greedy in-order match from `start`: bonuses for adjacent letters and segment
    /// starts, one point off per skipped character.
    private static func scatteredScore(_ word: [Unicode.Scalar], in id: [Unicode.Scalar], from start: Int) -> Int? {
        var score = scattered
        var position = start
        var previous: Int?
        for character in word {
            while position < id.count, id[position] != character { position += 1 }
            guard position < id.count else { return nil }
            if let previous {
                score += position == previous + 1 ? consecutive : -(position - previous - 1)
            }
            if startsBoundary(id, position) { score += boundary }
            previous = position
            position += 1
        }
        return score
    }

    private static func startsBoundary(_ id: [Unicode.Scalar], _ index: Int) -> Bool {
        index == 0 || separators.contains(id[index - 1])
    }
}
