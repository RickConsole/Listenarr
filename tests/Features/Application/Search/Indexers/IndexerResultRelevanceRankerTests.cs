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

namespace Listenarr.Tests.Features.Application.Search.Indexers
{
    [Trait("Name", "IndexerResultRelevanceRankerTests")]
    [Trait("Category", "Search")]
    public class IndexerResultRelevanceRankerTests
    {
        private static IndexerSearchResult Result(string title, int seeders = 0, string format = "MP3") => new IndexerSearchResult
        {
            Id = Guid.NewGuid().ToString(),
            Title = title,
            Seeders = seeders,
            Format = format,
            DownloadType = "Torrent"
        };

        [Fact]
        public void Rank_PutsLiteralTitleMatchFirst_IgnoringStopwordsAndSeeders()
        {
            var results = new List<IndexerSearchResult>
            {
                // High seeders but only matches the stopword "the".
                Result("The Book of the New Sun", seeders: 300),
                // Contains "hobbit" but a much noisier title.
                Result("Finding God in the Hobbit", seeders: 40),
                // The literal match, low seeders.
                Result("The Hobbit", seeders: 5),
            };

            var ranked = IndexerResultRelevanceRanker.Rank(results, "the hobbit");

            Assert.Equal("The Hobbit", ranked[0].Title);
            // The stopword-only, high-seeder title must not win.
            Assert.Equal("The Book of the New Sun", ranked[^1].Title);
        }

        [Fact]
        public void Rank_PrefersAudiobookNativeFormat_OnRelevanceTies()
        {
            var results = new List<IndexerSearchResult>
            {
                Result("Napoleon: A Life", seeders: 10, format: "MP3"),
                Result("Napoleon: A Life", seeders: 10, format: "M4B"),
            };

            var ranked = IndexerResultRelevanceRanker.Rank(results, "napoleon a life");

            Assert.Equal("M4B", ranked[0].Format);
        }

        [Fact]
        public void Rank_PreservesAllResults()
        {
            var results = new List<IndexerSearchResult>
            {
                Result("Alpha"),
                Result("Beta"),
                Result("Gamma"),
            };

            var ranked = IndexerResultRelevanceRanker.Rank(results, "napoleon");

            Assert.Equal(3, ranked.Count);
        }
    }
}
