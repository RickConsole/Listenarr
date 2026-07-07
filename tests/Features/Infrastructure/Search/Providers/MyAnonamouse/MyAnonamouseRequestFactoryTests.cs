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

namespace Listenarr.Tests.Features.Infrastructure.Search.Providers.MyAnonamouse
{
    [Trait("Name", "MyAnonamouseRequestFactoryTests")]
    [Trait("Category", "MyAnonamouse")]
    public class MyAnonamouseRequestFactoryTests
    {
        private static Indexer MakeIndexer() => new Indexer
        {
            Name = "MAM",
            Url = "https://www.myanonamouse.net",
            Implementation = "MyAnonamouse",
            Type = "Torrent"
        };

        private static string Key(string param) => Uri.EscapeDataString(param);

        [Fact]
        public void BuildSearchUri_OmitsBrowseLang_WhenSearchLanguageNotSet()
        {
            var uri = MyAnonamouseRequestFactory.BuildSearchUri(MakeIndexer(), "napoleon");

            Assert.DoesNotContain(Key("tor[browse_lang][]"), uri.Query);
        }

        [Fact]
        public void BuildSearchUri_EmitsBrowseLangPerId_ForCommaSeparatedSearchLanguage()
        {
            var request = new SearchRequest
            {
                MyAnonamouse = new MyAnonamouseOptions { SearchLanguage = "1,2" }
            };

            var uri = MyAnonamouseRequestFactory.BuildSearchUri(MakeIndexer(), "napoleon", request);

            Assert.Contains(Key("tor[browse_lang][]") + "=1", uri.Query);
            Assert.Contains(Key("tor[browse_lang][]") + "=2", uri.Query);
        }

        [Fact]
        public void BuildSearchUri_UsesProvidedStartNumber_ForPagination()
        {
            var uri = MyAnonamouseRequestFactory.BuildSearchUri(MakeIndexer(), "napoleon", null, perPage: 100, startNumber: 200);

            Assert.Contains(Key("tor[startNumber]") + "=200", uri.Query);
        }

        [Fact]
        public void BuildSearchUri_QuotesMultiWordQuery_AndNarrowsFields_WhenExactPhraseTitleOnly()
        {
            var uri = MyAnonamouseRequestFactory.BuildSearchUri(
                MakeIndexer(), "the hobbit", null, perPage: 100, startNumber: 0, exactPhrase: true, titleFieldsOnly: true);

            Assert.Contains(Key("tor[text]") + "=" + Uri.EscapeDataString("\"the hobbit\""), uri.Query);
            Assert.Contains(Key("tor[srchIn][author]") + "=false", uri.Query);
            Assert.Contains(Key("tor[srchIn][narrator]") + "=false", uri.Query);
            Assert.Contains(Key("tor[srchIn][title]") + "=true", uri.Query);
        }

        [Fact]
        public void BuildSearchUri_DoesNotQuoteSingleWord_EvenWhenExactPhrase()
        {
            var uri = MyAnonamouseRequestFactory.BuildSearchUri(
                MakeIndexer(), "napoleon", null, perPage: 100, startNumber: 0, exactPhrase: true);

            Assert.DoesNotContain(Key("tor[text]") + "=" + Uri.EscapeDataString("\"napoleon\""), uri.Query);
            Assert.Contains(Key("tor[text]") + "=napoleon", uri.Query);
        }
    }
}
