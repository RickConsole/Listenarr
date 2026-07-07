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
using System.Text.Json;
using System.Text.RegularExpressions;
using AsyncKeyedLock;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Search.Providers.MyAnonamouse
{
    /// <summary>
    /// Search provider for MyAnonamouse private tracker.
    /// Handles cookie-based authentication, JSON API responses, and optional per-result enrichment.
    /// </summary>
    public class MyAnonamouseSearchProvider : IIndexerSearchProvider
    {
        private readonly ILogger<MyAnonamouseSearchProvider> _logger;
        private readonly HttpClient _httpClient;
        private readonly IIndexerRepository _indexerRepository;

        // MAM caps a page at 100 results; deeper recall requires paging via tor[startNumber].
        private const int PerPage = 100;
        // Default ceiling on how many results a single search retrieves (≈3 page requests).
        private const int DefaultMaxResults = 300;
        // Below this many hits from the precise phrase pass, widen to a broad loose-token pass.
        private const int PhraseFallbackThreshold = 5;

        public string IndexerType => "MyAnonamouse";

        public MyAnonamouseSearchProvider(
            ILogger<MyAnonamouseSearchProvider> logger,
            HttpClient httpClient,
            IIndexerRepository indexerRepository)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _indexerRepository = indexerRepository ?? throw new ArgumentNullException(nameof(indexerRepository));
        }

        public async Task<List<IndexerSearchResult>> SearchAsync(Indexer indexer, string query, string? category, SearchRequest? request = null)
        {
            try
            {
                _logger.LogInformation("Searching MyAnonamouse for: {Query}", query);

                // Parse mam_id from AdditionalSettings (robust: case-insensitive and nested)
                var mamId = MyAnonamouseHelper.TryGetMamId(indexer.AdditionalSettings);

                if (string.IsNullOrEmpty(mamId))
                {
                    _logger.LogWarning("MyAnonamouse indexer {Name} missing mam_id", indexer.Name);
                    return new List<IndexerSearchResult>();
                }

                using var disposableClient = _httpClient.BaseAddress == null
                    ? MyAnonamouseHelper.CreateAuthenticatedHttpClient(mamId, indexer.Url)
                    : null;
                HttpClient httpClientToUse = disposableClient ?? _httpClient;
                var addCookieHeader = _httpClient.BaseAddress != null;

                var context = new MamSearchContext(indexer, request, mamId, httpClientToUse, addCookieHeader);
                var isMultiWord = query.Trim().Contains(' ');

                // Pass 1 (precision): quote multi-word queries as an exact phrase and restrict to
                // title/series fields. MAM has no relevance sort and treats spaces as a loose AND
                // across all enabled fields, so an unquoted broad query buries the literal match.
                var results = await PaginatedSearchAsync(context, query, exactPhrase: isMultiWord, titleFieldsOnly: isMultiWord);

                // Pass 2 (recall): if the phrase pass was thin, fall back to a broad loose-token
                // search across all fields and merge, deduping by result identity.
                if (isMultiWord && results.Count < PhraseFallbackThreshold)
                {
                    var broad = await PaginatedSearchAsync(context, query, exactPhrase: false, titleFieldsOnly: false);
                    results = MergeDedupe(results, broad);
                }

                mamId = context.MamId;

                // Optional per-result enrichment: fetch individual item pages to populate missing
                // fields. Runs once on the fully aggregated set.
                try
                {
                    // Respect global IncludeEnrichment and per-indexer MyAnonamouse options
                    var mamRequestOptions = request?.MyAnonamouse;
                    var shouldEnrich = request?.IncludeEnrichment == true && mamRequestOptions?.EnrichResults == true;
                    if (shouldEnrich)
                    {
                        var enrichTop = mamRequestOptions!.EnrichTopResults ?? 3;
                        await EnrichMyAnonamouseResultsAsync(indexer, results, enrichTop, mamId, httpClientToUse);
                    }
                }
                catch (Exception exEnrich) when (exEnrich is not OperationCanceledException && exEnrich is not OutOfMemoryException && exEnrich is not StackOverflowException)
                {
                    _logger.LogWarning(exEnrich, "MyAnonamouse enrichment step failed");
                }

                _logger.LogInformation("MyAnonamouse returned {Count} results", results.Count);
                return results;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
            {
                _logger.LogError(ex, "Error searching MyAnonamouse indexer {Name}", indexer.Name);
                return new List<IndexerSearchResult>();
            }
        }

        // Repeatedly fetches pages (tor[startNumber] += PerPage) until MAM returns a short/empty
        // page, a hard error, or the result cap is reached.
        private async Task<List<IndexerSearchResult>> PaginatedSearchAsync(
            MamSearchContext context,
            string query,
            bool exactPhrase,
            bool titleFieldsOnly)
        {
            var cap = context.Request?.Cap is int configuredCap && configuredCap > 0 ? configuredCap : DefaultMaxResults;
            var maxPages = (cap / PerPage) + 2; // safety bound so a misbehaving tracker can't loop forever
            var accumulated = new List<IndexerSearchResult>();
            var startNumber = 0;

            for (var page = 0; page < maxPages; page++)
            {
                var searchUri = MyAnonamouseRequestFactory.BuildSearchUri(
                    context.Indexer, query, context.Request, PerPage, startNumber, exactPhrase, titleFieldsOnly);

                var pageResults = await FetchSinglePageAsync(context, searchUri);
                if (pageResults == null)
                {
                    break; // hard error already logged
                }

                accumulated.AddRange(pageResults);

                // A page shorter than PerPage is the last page; MAM also returns an empty data set
                // (parsed to zero results) once startNumber runs past the total.
                if (pageResults.Count < PerPage || accumulated.Count >= cap)
                {
                    break;
                }

                startNumber += PerPage;
            }

            return accumulated.Count > cap ? accumulated.Take(cap).ToList() : accumulated;
        }

        // Fetches and parses one page. Returns null on a hard HTTP failure, otherwise the parsed
        // (possibly empty) result list. Persists a refreshed mam_id cookie when the tracker rotates it.
        private async Task<List<IndexerSearchResult>?> FetchSinglePageAsync(MamSearchContext context, Uri searchUri)
        {
            _logger.LogDebug(
                "MyAnonamouse API URL: {Url}",
                LogRedaction.RedactText(
                    searchUri.GetLeftPart(UriPartial.Path),
                    LogRedaction.GetSensitiveValuesFromEnvironment().Concat(new[] { context.Indexer.ApiKey ?? string.Empty })));

            var (searchResponse, _) = await OutboundRequestSecurity.SendWithValidatedRedirectsAsync(
                uri => MyAnonamouseRequestFactory.CreateSearchRequest(uri, context.MamId, context.AddCookieHeader),
                searchUri,
                context.HttpClient,
                _logger,
                allowPrivateTargets: true);
            using var response = searchResponse;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MyAnonamouse returned status {Status}", response.StatusCode);
                var errorContent = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("MyAnonamouse error response: {Content}", LogRedaction.RedactText(errorContent, LogRedaction.GetSensitiveValuesFromEnvironment().Concat(new[] { context.Indexer.ApiKey ?? string.Empty })));
                return null;
            }

            // Capture and persist an updated mam_id cookie if the tracker provided one in Set-Cookie
            try
            {
                var newMam = MyAnonamouseHelper.TryExtractMamIdFromResponse(response);
                if (!string.IsNullOrEmpty(newMam) && !string.Equals(newMam, context.MamId, StringComparison.Ordinal))
                {
                    _logger.LogInformation("MyAnonamouse: received updated mam_id from response for indexer {Name}", context.Indexer.Name);
                    var idx = await _indexerRepository.GetByIdAsync(context.Indexer.Id);
                    if (idx != null)
                    {
                        idx.AdditionalSettings = MyAnonamouseHelper.UpdateMamIdInAdditionalSettings(idx.AdditionalSettings, newMam);
                        await _indexerRepository.UpdateAsync(idx);
                        context.MamId = newMam;
                    }
                }
            }
            catch (Exception exMam) when (exMam is not OperationCanceledException && exMam is not OutOfMemoryException && exMam is not StackOverflowException)
            {
                _logger.LogDebug(exMam, "Failed to persist updated mam_id from MyAnonamouse response");
            }

            var jsonResponse = await response.Content.ReadAsStringAsync();
            _logger.LogDebug("MyAnonamouse raw response: {Response}", jsonResponse);
            return MyAnonamouseResponseParser.Parse(jsonResponse, context.Indexer, _logger);
        }

        // Concatenate two passes, keeping the primary (phrase) ordering first and dropping
        // duplicates by result identity (page URL, download reference, or id).
        private static List<IndexerSearchResult> MergeDedupe(List<IndexerSearchResult> primary, List<IndexerSearchResult> secondary)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var merged = new List<IndexerSearchResult>(primary.Count + secondary.Count);
            foreach (var result in primary.Concat(secondary))
            {
                var key = !string.IsNullOrWhiteSpace(result.ResultUrl)
                    ? result.ResultUrl
                    : !string.IsNullOrWhiteSpace(result.DownloadReference)
                        ? result.DownloadReference
                        : result.Id;

                if (string.IsNullOrWhiteSpace(key) || seen.Add(key))
                {
                    merged.Add(result);
                }
            }

            return merged;
        }

        // Carries the per-search HTTP context so paging/fallback passes reuse one client and can
        // propagate a rotated mam_id across pages.
        private sealed class MamSearchContext
        {
            public MamSearchContext(Indexer indexer, SearchRequest? request, string mamId, HttpClient httpClient, bool addCookieHeader)
            {
                Indexer = indexer;
                Request = request;
                MamId = mamId;
                HttpClient = httpClient;
                AddCookieHeader = addCookieHeader;
            }

            public Indexer Indexer { get; }
            public SearchRequest? Request { get; }
            public string MamId { get; set; }
            public HttpClient HttpClient { get; }
            public bool AddCookieHeader { get; }
        }

        private async Task EnrichMyAnonamouseResultsAsync(Indexer indexer, List<IndexerSearchResult> results, int topN, string? mamId, HttpClient httpClient)
        {
            if (results == null || results.Count == 0) return;
            if (topN <= 0) return;

            var candidates = results.Where(r => (r.Grabs == 0 || r.Files == 0 || string.IsNullOrEmpty(r.Format) || string.IsNullOrEmpty(r.Language))).Take(topN).ToList();
            if (!candidates.Any()) return;

            _logger.LogDebug("Enriching {Count} MyAnonamouse results (topN={TopN})", candidates.Count, topN);

            using var sem = new AsyncNonKeyedLocker(4);
            var tasks = candidates.Select(async r =>
            {
                using var lockHandle = await sem.LockAsync();
                try
                {
                    if (string.IsNullOrEmpty(r.ResultUrl)) return;

                    // Extract torrent ID from result URL
                    var idMatch = Regex.Match(r.ResultUrl, @"/t/(\d+)");
                    if (!idMatch.Success) return;
                    var torrentId = idMatch.Groups[1].Value;

                    // Request JSON detail endpoint
                    var detailUrl = $"{indexer.Url.TrimEnd('/')}/tor/js/loadTorrentJSONBasic.php?id={torrentId}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, detailUrl);
                    req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                    req.Headers.Accept.ParseAdd("application/json");
                    if (!string.IsNullOrEmpty(mamId)) req.Headers.Add("Cookie", $"mam_id={mamId}");

                    using var resp = await httpClient.SendAsync(req);
                    if (!resp.IsSuccessStatusCode) return;
                    var json = await resp.Content.ReadAsStringAsync();

                    // Parse JSON for enrichment fields
                    try
                    {
                        using var detailDocument = JsonDocument.Parse(json);
                        var detail = detailDocument.RootElement;

                        if (detail.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
                        {
                            detail = dataProp;
                        }
                        else if (detail.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.Object)
                        {
                            detail = respProp;
                        }

                        var grabs = 0;
                        var grabKeys = new[] { "grabs", "snatches", "snatched", "snatched_count", "snatches_count", "numgrabs", "num_grabs", "grab_count", "times_completed", "time_completed", "downloaded", "times_downloaded", "completed" };
                        foreach (var gEl in grabKeys.Where(key => detail.TryGetProperty(key, out _)).Select(key => detail.GetProperty(key)))
                        {
                            if (gEl.ValueKind == JsonValueKind.Number)
                            {
                                grabs = gEl.GetInt32();
                                break;
                            }
                            else if (gEl.ValueKind == JsonValueKind.String && int.TryParse(gEl.GetString(), out var gtmp))
                            {
                                grabs = gtmp;
                                break;
                            }
                        }

                        var files = 0;
                        if (detail.TryGetProperty("files", out var filesElem) && filesElem.ValueKind == JsonValueKind.Number)
                        {
                            files = filesElem.GetInt32();
                        }

                        var format = "";
                        if (detail.TryGetProperty("filetype", out var formatElem) && formatElem.ValueKind == JsonValueKind.String)
                        {
                            format = formatElem.GetString() ?? "";
                        }

                        var langCode = "";
                        if (detail.TryGetProperty("lang_code", out var langElem) && langElem.ValueKind == JsonValueKind.String)
                        {
                            langCode = langElem.GetString() ?? "";
                        }

                        // Apply values
                        if (grabs > 0) r.Grabs = grabs;
                        if (files > 0) r.Files = files;
                        if (!string.IsNullOrEmpty(format) && string.IsNullOrEmpty(r.Format)) r.Format = format.ToUpper();
                        if (!string.IsNullOrEmpty(langCode) && string.IsNullOrEmpty(r.Language)) r.Language = SearchResultAttributeParser.ParseLanguageFromCode(langCode);

                        _logger.LogDebug("Enriched MyAnonamouse result {Id}: grabs={Grabs}, files={Files}, format={Format}, language={Language}", r.Id, r.Grabs, r.Files, r.Format, r.Language);
                    }
                    catch (Exception exParse) when (exParse is not OperationCanceledException && exParse is not OutOfMemoryException && exParse is not StackOverflowException)
                    {
                        _logger.LogDebug(exParse, "Failed to parse MyAnonamouse detail JSON for {Id}", r.Id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
                {
                    _logger.LogDebug(ex, "Failed to enrich MyAnonamouse result {Id}", r.Id);
                }
            }).ToArray();

            await Task.WhenAll(tasks);
        }

    }
}
