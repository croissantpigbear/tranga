using API.Library;

namespace Tests;

public class DuplicateFinderTests
{
    private static DuplicateFinder.Series S(string key, string name, string[]? alt = null, string[]? links = null,
        (string, string)[]? pages = null, long? mu = null) =>
        new(key, name, alt ?? [], links ?? [], pages ?? [], mu);

    [Fact]
    public void SameMangaUpdatesEntry_DifferentNames_IsADuplicate()
    {
        var pairs = DuplicateFinder.FindPairs([
            S("a", "Kanojo, Okarishimasu", pages: [("MangaDex", "1")], mu: 42),
            S("b", "Rent-A-Girlfriend", pages: [("MangaKatana", "x")], mu: 42),
        ]);
        Assert.Single(pairs);
        Assert.Contains("Same MangaUpdates entry", pairs[0].Reasons);
    }

    [Fact]
    public void AltTitleNamingTheOther_IsADuplicate()
    {
        var pairs = DuplicateFinder.FindPairs([
            S("a", "Kanojo, Okarishimasu", alt: ["Rent-A-Girlfriend"]),
            S("b", "Rent-A-Girlfriend"),
        ]);
        Assert.Single(pairs);
        Assert.Contains(pairs[0].Reasons, r => r.Contains("alternative title"));
    }

    [Fact]
    public void FranchiseParts_AreNotDuplicates()
    {
        var pairs = DuplicateFinder.FindPairs([
            S("capsule", "Gacha Gacha ~Capsule~", alt: ["Gacha Gacha"], links: ["https://anilist.co/manga/30347"], mu: 1),
            S("secret", "Gacha Gacha - Secret", alt: ["Gacha Gacha"], links: ["https://anilist.co/manga/30347"], mu: 2),
        ]);
        Assert.Empty(pairs);
    }

    [Fact]
    public void DifferentPagesOnTheSameWebsite_OnlyWithTheSameMangaUpdatesEntry()
    {
        Assert.Empty(DuplicateFinder.FindPairs([
            S("a", "Destiny Lovers", pages: [("MangaDex", "1")]),
            S("b", "Destiny Lovers", pages: [("MangaDex", "2")]),
        ]));
        var pairs = DuplicateFinder.FindPairs([
            S("a", "Destiny Lovers", pages: [("MangaDex", "1")], mu: 7),
            S("b", "Destiny Lovers", pages: [("MangaDex", "2")], mu: 7),
        ]);
        Assert.Single(pairs);
        Assert.Contains(pairs[0].Reasons, r => r.StartsWith("Note:"));
    }

    [Fact]
    public void AdultEdition_IsNotADuplicate()
    {
        Assert.Empty(DuplicateFinder.FindPairs([
            S("a", "Destiny Lovers", mu: 7),
            S("b", "Destiny Lovers [R18]", mu: 7),
        ]));
    }

    [Fact]
    public void IgnoredPairs_AreLeftOut_AndGroupsJoinChains()
    {
        DuplicateFinder.Series[] library =
        [
            S("a", "Blue Lock", mu: 5), S("b", "BLUE LOCK"), S("c", "Blue-Lock", pages: [("X", "1")])
        ];
        var pairs = DuplicateFinder.FindPairs(library);
        Assert.Single(DuplicateFinder.Group(pairs));
        Assert.Equal(3, DuplicateFinder.Group(pairs)[0].Count);
        var ignored = new HashSet<string> { DuplicateFinder.IgnoreKey("a", "b"), DuplicateFinder.IgnoreKey("a", "c"), DuplicateFinder.IgnoreKey("b", "c") };
        Assert.Empty(DuplicateFinder.FindPairs(library, ignored));
    }
}
