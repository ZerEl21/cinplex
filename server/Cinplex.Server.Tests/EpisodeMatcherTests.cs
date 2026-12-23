using Cinplex.Server.Metadata;
using static Cinplex.Server.Metadata.EpisodeMatcher;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class EpisodeMatcherTests
{
    private static RemoteEpisode Episode(int n, string name, int? id = null) =>
        new(n, 1, n, (id ?? n).ToString(), name, new DateOnly(2002, 9, n));

    private static readonly RemoteEpisode Train = Episode(1, "The Train Job", 1048594);
    private static readonly RemoteEpisode Bush = Episode(2, "Bushwhacked", 1048595);
    private static readonly RemoteEpisode Pilot = Episode(11, "Serenity", 1048593);
    private static readonly RemoteEpisode Shared = Episode(9, "War Stories");
    private static readonly SeasonSnapshot Firefly = new(1, null, [
        new(Standard, [Train, Bush, Shared, Pilot]),
        new("dvd", [Pilot with { Position = 1 }, Train with { Position = 2 }, Bush with { Position = 3 }, Shared])
    ], DateTime.UtcNow.AddDays(1));

    [TestMethod]
    [DataRow("The Train Job", "Bushwhacked", "standard", 1)]
    [DataRow("Serenity", "The Train Job", "dvd", 11)]
    [DataRow("Serenity", null, null, null)]
    [DataRow("Same", "Same", null, null)]
    [DataRow("Серия 1", "Episode 2", null, null)]
    [DataRow(null, null, null, null)]
    public void FireflyOrderRequiresDiscriminatingEvidence(string? first, string? second, string? order, int? original)
    {
        var links = Bind([new(1, [1], 0, first), new(1, [2], 0, second), new(1, [9], 0)], Firefly);
        Assert.AreEqual(order, links[0].Order);
        Assert.AreEqual(original, links[0].Episode?.Number);
        Assert.AreEqual(Shared.Id, links[2].Episode?.Id);
        if (order == null)
            Assert.IsNull(links[1].Episode);
    }

    [TestMethod]
    public void SeparateReleasesWithDifferentOrdersAndSharedLocalNumbers()
    {
        var links = Bind([new(1, [1], 0, Train.Name), new(1, [2], 0, Bush.Name),
            new(1, [1], 1, Pilot.Name), new(1, [2], 1, Train.Name),
            new(1, [1], 2, TmdbEpisode: Pilot.Id), new(1, [1], 3, TmdbEpisode: "888")], Firefly);
        CollectionAssert.AreEqual(new[] { Train.Id, Bush.Id, Pilot.Id, Train.Id, Pilot.Id, null },
            links.OrderBy(l => l.File).Select(l => l.Episode?.Id).ToArray());
    }

    [TestMethod]
    [DataRow("Серии 1 и 3", "1,3", true)]
    [DataRow("Серии 1 и 3", "3,1", false)]
    [DataRow("Серии 1–3", "1,2,3", true)]
    [DataRow("Episodes 1-3", "1,3", false)]
    [DataRow("Серии 1 и 3", "1", false)]
    public void ExactOrderedBlock(string label, string list, bool expected)
    {
        var remote = Episode(1, label) with { Block = Block(label, 1) };
        var snapshot = Firefly with { Orders = [new(Standard, [remote])] };
        var numbers = list.Split(',').Select(int.Parse).ToArray();
        var links = Bind([new(1, numbers, 0)], snapshot);
        Assert.HasCount(numbers.Length, links);
        Assert.IsTrue(links.All(l => (l.Episode != null) == expected));
        CollectionAssert.AreEqual(Enumerable.Range(0, numbers.Length).ToArray(), links.Select(l => l.Ordinal).ToArray());
    }

    [TestMethod]
    [DataRow("unique", true)]
    [DataRow("differentDate", true)]
    [DataRow("differentNumber", false)]
    [DataRow("differentTitle", false)]
    [DataRow("unknown", true)]
    [DataRow("sameDay", true)]
    [DataRow("duplicate", false)]
    [DataRow("incomplete", false)]
    [DataRow("otherSeason", false)]
    [DataRow("block", false)]
    [DataRow("otherOrder", false)]
    public void SupplementUsesConfirmedOrderRegardlessOfPremiereDates(string mode, bool translated)
    {
        var original = Train with { Date = mode == "unknown" ? null : Train.Date };
        var first = Firefly with { Orders = [new(Standard, [original, Bush])] };
        var other = original with
        {
            Name = "Ограбление поезда",
            Alias = mode == "differentTitle" ? "Serenity" : Train.Name,
            Number = mode == "differentNumber" ? 11 : 1,
            Season = mode == "otherSeason" ? 2 : 1,
            Block = mode == "block" ? [1, 2] : null,
            Date = mode == "differentDate" ? Pilot.Date : original.Date
        };
        var tail = mode switch { "sameDay" => Bush with { Date = Train.Date }, "duplicate" => other, _ => Bush };
        var second = first with
        {
            Orders = [new(mode == "otherOrder" ? "dvd" : Standard, [other, tail])],
            IncompleteOrders = mode == "incomplete"
        };
        var hit = Supplement(first, second).Orders[0].Episodes[0];
        Assert.AreEqual(translated ? "Ограбление поезда" : Train.Name, hit.Name);
        Assert.AreEqual(Train.Id, hit.Id);
        Assert.AreEqual(original.Date, hit.Date);
    }

    [TestMethod]
    public void SeriesSeasonYearComesFromThePremiereOrFirstEpisodeOnly()
    {
        var december = Train with { Date = new DateOnly(2020, 12, 31) };
        var january = Bush with { Date = new DateOnly(2021, 1, 7) };
        var winter = Firefly with { Orders = [new(Standard, [january, december])] };
        Assert.AreEqual(2020, winter.StartYear);
        Assert.AreEqual(Bush.Id, Bind([new(1, [2], 0, Year: 2020)], winter).Single().Episode?.Id);
        Assert.AreEqual(Train.Id, Bind([new(1, [1], 0, Date: new DateOnly(2021, 1, 1), TmdbEpisode: Train.Id)],
            winter).Single().Episode?.Id);
        Assert.AreEqual(2019, (winter with { PremiereYear = 2019 }).StartYear);
        Assert.IsNull((winter with { Orders = [new(Standard, [january])] }).StartYear);
        Assert.IsNull((winter with { Number = 0, PremiereYear = 2019 }).StartYear);
    }

    [TestMethod]
    public void SeriesSupplementKeepsRussianFieldsAndChecksSeasonStructure()
    {
        var primary = Firefly with
        {
            Orders = [new(Standard, [Train with { Name = null }, Bush with { Name = "Западня" }])]
        };
        var backup = primary with
        {
            Orders = [new(Standard, [Train with { Name = "Ограбление поезда" },
                Bush with { Name = "Западня" }])]
        };
        var filled = Supplement(primary, backup).Orders.Single().Episodes;
        Assert.AreEqual("Ограбление поезда", filled[0].Name);
        Assert.AreEqual("Западня", filled[1].Name);
        var shifted = backup with { Orders = [new(Standard, [backup.Orders[0].Episodes[0]])] };
        Assert.IsNull(Supplement(primary, shifted).Orders[0].Episodes[0].Name);
        Assert.AreSame(Firefly, Supplement(Firefly, backup));
    }

    [TestMethod]
    public void NoGuessFromLengthOrMissingRows()
    {
        var season = Firefly with { Orders = [new(Standard, [Train, Bush, Bush, Pilot])] };
        var results = Bind([new(1, [1, 3], 0), new(1, [2], 1), new(1, [11], 1, Date: Train.Date),
            new(1, [11], 2, Year: 2003), new(1, [11], 3, "The Train Job")], season);
        Assert.AreEqual(Train.Id, results[0].Episode?.Id);
        Assert.IsTrue(results.Skip(1).All(d => d.Episode == null));
    }
}
