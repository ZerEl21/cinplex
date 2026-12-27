using System.Text.Json;
using Cinplex.Server.Metadata;
using Cinplex.Server.Recognition;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class MovieLookupTests
{
    private static MetadataRequest Query(string name = "Маяк", int? year = 2019, string? alternate = null,
        params IdHint[] hints) => new(new("Movie", name, alternate, year, hints), null, null, null);

    private static Task<MovieResponse> Reply(object value) =>
        Task.FromResult(new MovieResponse(JsonSerializer.SerializeToElement(value), DateTime.UtcNow.AddDays(1)));

    [TestMethod]
    [DataRow(MovieLookup.PK)]
    [DataRow(MovieLookup.KU)]
    public async Task ProviderCanConfirmFileNameAfterMissingEmbeddedName(string provider)
    {
        var pk = provider == MovieLookup.PK;
        var request = Query("Свет вдали");
        request = request with { Title = request.Title with { FallbackNames = [new("Маяк")] } };
        object movie = pk ? new { id = 42, name = "Маяк", year = 2019, type = "movie" } :
            new { kinopoiskId = 42, nameRu = "Маяк", year = 2019, type = "FILM" };
        var calls = new List<string>();
        var answer = await MovieLookup.FindAsync(provider, request, path =>
        {
            calls.Add(Uri.UnescapeDataString(path));
            if (!path.Contains('?'))
                return Reply(movie);
            return Reply(pk ? new { docs = new[] { movie } } : new { items = new[] { movie } });
        });
        Assert.AreEqual(new ExternalId(MovieLookup.KpId, "42"), ((MatchedTitle)answer).Id);
        Assert.HasCount(3, calls);
        Assert.Contains("Свет вдали", calls[0]);
        Assert.Contains("Маяк", calls[1]);
    }

    [TestMethod]
    public void FullSizeYandexBackdropComesBeforeTheOriginalApiLink()
    {
        const string prefix = "https://cdnrrviubnyuntopbez5.svc.cdn.yandex.net/get-ott/1234/abcde/";
        var link = prefix + "1344x756";
        CollectionAssert.AreEqual(new[] { prefix + "orig", link }, MovieLookup.Backdrops(link));
        CollectionAssert.AreEqual(new[] { prefix + "orig" }, MovieLookup.Backdrops(prefix + "orig"));
        CollectionAssert.AreEqual(new[] { prefix + "3840x2160" }, MovieLookup.Backdrops(prefix + "3840x2160"));
        foreach (var invalid in new[] { link + "?signed=abc", link + "#fragment", link.Replace("https:", "http:"),
            link.Replace(".net/", ".net.example.org/"), link.Replace("/get-ott/", "/get-other/"),
            link.Replace("abcde", "../secret"), "https://127.0.0.1/get-ott/1234/abcde/1344x756" })
            Assert.IsEmpty(MovieLookup.Backdrops(invalid));
    }

    [TestMethod]
    [DataRow("Матрица", 1999, 301)]
    [DataRow("Брат", 1997, 41519)]
    [DataRow("Дюна", 1984, 101)]
    [DataRow("Дюна", 2021, 202)]
    [DataRow("Один дома 2", 1992, 5928)]
    [DataRow("1917", 2019, 404)]
    [DataRow("Бегущий по лезвию 2049", 2017, 405)]
    [DataRow("Проверка на дорогах", 1971, 406)]
    [DataRow("千と千尋の神隠し", 2001, 407)]
    public async Task BlindChoiceUsesWholePageAndExactYear(string title, int year, int expected)
    {
        // Синтетическая выдача одинакова для двух написаний API.
        // Контрольный ID известен только тесту, в имени и запросе подсказок нет.
        foreach (var pk in new[] { true, false })
        {
            object Data(int id, string name, int release, bool serial = false) => pk
                ? new { id, name, year = release, type = serial ? "tv-series" : "movie", isSeries = serial }
                : new { kinopoiskId = id, nameRu = name, year = release, type = serial ? "TV_SERIES" : "FILM", serial };
            var candidates = new List<object>
            {
                Data(10, title, year + 1), Data(11, title, year - 1), Data(12, title, year, true),
                Data(13, title + " 2", year), Data(14, title + " UK", year), Data(15, "Тёзка", year),
                Data(16, title + " II", year), Data(17, title + " 2049", year)
            };
            candidates.Add(Data(expected, title, year));
            int calls = 0;
            var result = await MovieLookup.FindAsync(pk ? MovieLookup.PK : MovieLookup.KU, Query(title, year), path =>
            {
                calls++;
                if (calls == 1)
                {
                    Assert.AreEqual(pk ? $"movie/search?query={Uri.EscapeDataString(title)}&limit=50" :
                        $"films?keyword={Uri.EscapeDataString(title)}&type=FILM&yearFrom={year}&yearTo={year}", path);
                    return Reply(pk ? new { docs = candidates } : new { items = candidates });
                }
                Assert.AreEqual((pk ? "movie/" : "films/") + expected, path);
                return Reply(candidates.Last());
            });
            Assert.AreEqual(2, calls);
            Assert.AreEqual(new ExternalId("kinopoisk", expected.ToString()), ((MatchedTitle)result).Id);
        }
    }

    [TestMethod]
    [DataRow("D:\\Films\\Private.mkv")]
    [DataRow("https://example.invalid/title")]
    [DataRow("Film\r\nRelease")]
    public async Task PrivateContainerPathNeverLeavesMachine(string path)
    {
        Assert.AreEqual(new NoMatch(Rejection.Incomplete),
            await MovieLookup.FindAsync(MovieLookup.PK, Query(path), _ => throw new AssertFailedException()));
    }

    [TestMethod]
    public async Task NoYearAndSeriesNeverReachMovieApi()
    {
        var request = Query("Дюна", null);
        foreach (var query in new[] { request, request with { Title = request.Title with { Kind = "Series", Year = 2021 } } })
            Assert.AreEqual(new NoMatch(Rejection.Incomplete),
                await MovieLookup.FindAsync(MovieLookup.PK, query, _ => throw new AssertFailedException()));
    }

    [TestMethod]
    [DataRow("poiskkino", "Две башни", "Kingdom: The Two Towers", true)]
    [DataRow("unofficial", "Две башни", "Kingdom: The Two Towers", true)]
    [DataRow("poiskkino", "Kingdom: The Two Towers", "Две башни", true)]
    [DataRow("unofficial", "Королевство: Две башни", "The Two Towers", true)]
    [DataRow("poiskkino", "Две башни", null, false)]
    [DataRow("poiskkino", "Две башни", "The Two Towers", false)]
    [DataRow("poiskkino", "Две башни", "Kingdom: The Two Towers 2", false)]
    [DataRow("poiskkino", "Башни", "Kingdom: The Two Towers", false)]
    [DataRow("poiskkino", "Две башни 2", "Kingdom: The Two Towers", false)]
    [DataRow("poiskkino", "Королевство", "Kingdom: The Two Towers", false)]
    [DataRow("poiskkino", "Две башни UK", "Kingdom: The Two Towers", false)]
    public async Task SubtitleNeedsACompleteIndependentName(string service, string name, string? other, bool accept)
    {
        var movie = new
        {
            id = 42,
            kinopoiskId = 42,
            name = "Королевство: Две башни",
            nameRu = "Королевство: Две башни",
            alternativeName = "Kingdom: The Two Towers",
            nameOriginal = "Kingdom: The Two Towers",
            type = service == MovieLookup.PK ? "movie" : "FILM",
            year = 2002
        };
        var result = await MovieLookup.FindAsync(service, Query(name, 2002, other), path =>
            path.Contains('?') ? Reply(new { docs = new[] { movie }, items = new[] { movie } }) : Reply(movie));
        Assert.AreEqual(accept, result is MatchedTitle);
    }

    [TestMethod]
    public async Task AlternateNameCanFindAnAliasButMustAgreeWithDetails()
    {
        var query = Query(alternate: "The Lighthouse");
        foreach (var conflict in new[] { false, true })
        {
            var result = await MovieLookup.FindAsync(MovieLookup.PK, query, path => path switch
            {
                "movie/search?query=The%20Lighthouse&limit=50" =>
                    Reply(new { docs = new[] { new { id = 42, name = "The Lighthouse", year = 2019 } } }),
                "movie/42" => Reply(new
                {
                    id = 42,
                    name = "Маяк",
                    type = "movie",
                    year = 2019,
                    alternativeName = conflict ? "Another" : "The Lighthouse",
                    shortDescription = "A story",
                    description = "История о маяке"
                }),
                _ => Reply(new { docs = Array.Empty<object>() })
            });
            if (conflict)
                Assert.AreEqual(new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName), result);
            else
                Assert.AreEqual("Маяк", ((MatchedTitle)result).Name);
        }
    }

    [TestMethod]
    [DataRow(43, "Маяк", 2019, "tt0001234", "movie")]
    [DataRow(42, "Маяк 2", 2019, "tt0001234", "movie")]
    [DataRow(42, "Маяк", 2020, "tt0001234", "movie")]
    [DataRow(42, "Маяк", 2019, "tt9999999", "movie")]
    [DataRow(42, "Маяк", 2019, "tt0001234", "tv-series")]
    public async Task HintCannotOverrideContradiction(int id, string name, int year, string imdb, string type)
    {
        var request = Query("Маяк", 2019, null, new("kinopoisk", "42"), new("imdb", "tt0001234"));
        var result = await MovieLookup.FindAsync(MovieLookup.PK, request, path =>
        {
            Assert.AreEqual("movie/42", path);
            return Reply(new { id, name, year, type, externalId = new { imdb, kpHD = "42" } });
        });
        Assert.AreEqual(Rejection.Conflict, ((NoMatch)result).Reason);
        Assert.IsNotNull(((NoMatch)result).Issue);
    }

    [TestMethod]
    [DataRow("poiskkino", "imdb", "tt0001234", "movie?externalId.imdb=tt0001234")]
    [DataRow("unofficial", "imdb", "tt0001234", "films?imdbId=tt0001234")]
    [DataRow("poiskkino", "tmdb", "305", "movie?externalId.tmdb=305&isSeries=false")]
    public async Task ExternalIdQueryPreservesNamespaces(string provider, string hint, string value, string first)
    {
        var request = Query("Маяк", 2019, null, new IdHint(hint, value));
        var movie = new
        {
            id = 42,
            kinopoiskId = 42,
            name = "Маяк",
            nameRu = "Маяк",
            year = 2019,
            type = provider == MovieLookup.PK ? "movie" : "FILM",
            imdbId = "tt0001234",
            externalId = new { imdb = "tt0001234", tmdb = 305, kpHD = "88" }
        };
        var result = await MovieLookup.FindAsync(provider, request, path => path == first
            ? Reply(new { docs = new[] { movie }, items = new[] { movie } }) : Reply(movie));
        Assert.AreEqual(new ExternalId("kinopoisk", "42"), ((MatchedTitle)result).Id);
        Assert.AreEqual("tt0001234", ((MatchedTitle)result).Imdb);
    }

    [TestMethod]
    public async Task SecondSourceChecksBothNamesakesAndNeverBreaksTiesByRank()
    {
        var request = Query();
        var result = await MovieLookup.FindAsync(MovieLookup.PK, request, _ => Reply(new
        {
            docs = new[] { new { id = 1, name = "Маяк", year = 2019 }, new { id = 2, name = "Маяк", year = 2019 } }
        }));
        Assert.AreEqual(Rejection.Ambiguous, ((NoMatch)result).Reason);
        request = request with { Candidates = ((NoMatch)result).Candidates };
        foreach (var conflict in new[] { false, true })
        {
            var checkedPaths = new List<string>();
            var second = await MovieLookup.FindAsync(MovieLookup.KU, request, path =>
            {
                checkedPaths.Add(path);
                return Reply(new
                {
                    kinopoiskId = path == "films/1" ? 1 : 2,
                    type = "FILM",
                    nameRu = "Маяк",
                    year = conflict && path == "films/1" ? 2017 : 2019
                });
            });
            CollectionAssert.AreEqual(new[] { "films/1", "films/2" }, checkedPaths);
            if (conflict)
                Assert.AreEqual("2", ((MatchedTitle)second).Id.Value);
            else
                Assert.AreEqual(new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates), second);
        }
    }
}
