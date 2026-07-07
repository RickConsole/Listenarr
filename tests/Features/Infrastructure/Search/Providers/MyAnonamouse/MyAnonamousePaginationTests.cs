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

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.MyAnonamouse
{
    [Trait("Name", "MyAnonamousePaginationTests")]
    [Trait("Category", "MyAnonamouse")]
    public class MyAnonamousePaginationTests
    {
        private static Indexer MakeIndexer() => new Indexer
        {
            Name = "MAM",
            Url = "https://www.myanonamouse.net",
            Type = "Torrent",
            Implementation = "MyAnonamouse",
            IsEnabled = true,
            AdditionalSettings = "{ \"mam_id\": \"test_mam\" }"
        };

        private static MyAnonamouseSearchProvider MakeProvider(HttpClient httpClient) => new MyAnonamouseSearchProvider(
            NullLogger<MyAnonamouseSearchProvider>.Instance,
            httpClient,
            Mock.Of<IIndexerRepository>());

        [Fact]
        public async Task SearchAsync_PaginatesUntilShortPage()
        {
            var startNumbers = new List<int>();
            var handler = new StubHandler(req =>
            {
                var decoded = Uri.UnescapeDataString(req.RequestUri?.Query ?? string.Empty);
                var start = ParseIntParam(decoded, "tor[startNumber]=");
                startNumbers.Add(start);
                // First page is full (100) so paging continues; second page is short so it stops.
                var count = start == 0 ? 100 : 30;
                return Ok(BuildResponse(start, count));
            });

            using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://www.myanonamouse.net") };

            var results = await MakeProvider(httpClient).SearchAsync(MakeIndexer(), "Napoleon", null, new SearchRequest());

            Assert.Equal(new[] { 0, 100 }, startNumbers);
            Assert.Equal(130, results.Count);
        }

        [Fact]
        public async Task SearchAsync_MultiWord_RunsPhrasePassThenBroadFallback()
        {
            var queries = new List<string>();
            var handler = new StubHandler(req =>
            {
                var decoded = Uri.UnescapeDataString(req.RequestUri?.Query ?? string.Empty);
                queries.Add(decoded);
                var isPhrasePass = decoded.Contains("tor[text]=\"the hobbit\"", StringComparison.Ordinal);
                // Phrase pass returns too few, so the broad fallback pass must run and merge.
                return isPhrasePass ? Ok(BuildResponse(0, 2)) : Ok(BuildResponse(1000, 3));
            });

            using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://www.myanonamouse.net") };

            var results = await MakeProvider(httpClient).SearchAsync(MakeIndexer(), "the hobbit", null, new SearchRequest());

            // Phrase pass: quoted text, author field disabled.
            Assert.Contains(queries, q =>
                q.Contains("tor[text]=\"the hobbit\"", StringComparison.Ordinal)
                && q.Contains("tor[srchIn][author]=false", StringComparison.Ordinal));

            // Broad fallback pass: unquoted text, author field enabled.
            Assert.Contains(queries, q =>
                q.Contains("tor[text]=the hobbit", StringComparison.Ordinal)
                && !q.Contains("\"the hobbit\"", StringComparison.Ordinal)
                && q.Contains("tor[srchIn][author]=true", StringComparison.Ordinal));

            // 2 (phrase) + 3 (fallback), all unique ids -> merged.
            Assert.Equal(5, results.Count);
        }

        private static HttpResponseMessage Ok(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };

        private static string BuildResponse(int start, int count)
        {
            var items = Enumerable.Range(start, count).Select(i =>
                $"{{ \"guid\": \"https://www.myanonamouse.net/t/{i}\", \"title\": \"Napoleon {i}\", \"size\": \"1000\" }}");
            return "[" + string.Join(",", items) + "]";
        }

        private static int ParseIntParam(string decodedQuery, string marker)
        {
            var idx = decodedQuery.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) return -1;
            var rest = decodedQuery[(idx + marker.Length)..];
            var end = rest.IndexOf('&');
            var value = end >= 0 ? rest[..end] : rest;
            return int.TryParse(value, out var parsed) ? parsed : -1;
        }

        private sealed class StubHandler : DelegatingHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(_responder(request));
        }
    }
}
