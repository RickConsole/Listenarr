/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

namespace Listenarr.Application.Search.Indexers.Common;

/// <summary>
/// Re-ranks raw indexer/torrent results by how well their title matches the search query.
/// Indexers like MyAnonamouse have no relevance sort, so without this the literal title match
/// gets buried under high-seeder but loosely-matched noise. Ordering only — nothing is dropped,
/// so recall is preserved.
/// </summary>
internal static class IndexerResultRelevanceRanker
{
    // Common English stopwords that would otherwise let a query like "the hobbit" score a match
    // on any title containing "the". Stripped from the query before scoring.
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "by", "at", "from", "is", "it"
    };

    public static List<IndexerSearchResult> Rank(IReadOnlyList<IndexerSearchResult> results, string query)
    {
        if (results == null || results.Count == 0)
        {
            return new List<IndexerSearchResult>();
        }

        // Fall back to the raw query if it is entirely stopwords (nothing meaningful to score on).
        var stripped = StripStopWords(query);
        var scoreQuery = string.IsNullOrWhiteSpace(stripped) ? (query ?? string.Empty) : stripped;

        return results
            .Select(result => new { Result = result, Score = ComputeRelevance(result, scoreQuery) })
            .OrderByDescending(scored => scored.Score)
            .ThenByDescending(scored => FormatRank(scored.Result.Format))
            .ThenByDescending(scored => scored.Result.Seeders ?? 0)
            .Select(scored => scored.Result)
            .ToList();
    }

    private static double ComputeRelevance(IndexerSearchResult result, string query)
    {
        var containment = SearchResultMatchEvaluator.ComputeContainmentScore(
            SearchResultConverters.ToSearchResult(result), query);
        var fuzzy = SearchResultMatchEvaluator.ComputeFuzzySimilarity(result.Title, query);
        return (0.7 * containment) + (0.3 * fuzzy);
    }

    // Prefer audiobook-native formats on ties (mirrors MouseSearch's filetype weighting).
    private static int FormatRank(string? format) => (format ?? string.Empty).ToUpperInvariant() switch
    {
        "M4B" => 3,
        "M4A" => 2,
        "MP3" => 1,
        _ => 0
    };

    private static string StripStopWords(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var kept = query
            .Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !StopWords.Contains(token))
            .ToArray();

        return string.Join(' ', kept);
    }
}
