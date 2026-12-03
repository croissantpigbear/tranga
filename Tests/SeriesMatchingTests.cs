using API.Schema.MangaContext;

namespace Tests;

/// <summary>"Title" and "Title [R18]" / "Title (Colored)" are different series</summary>
public class SeriesMatchingTests
{
    [Theory]
    [InlineData("Danjo-hi 1:39 no Heikou Sekai wa Omoi no Hoka Futsuu", "")]
    [InlineData("Danjo-hi 1:39 no Heikou Sekai wa Omoi no Hoka Futsuu [R18]", "r18")]
    [InlineData("Title (Colored)", "color")]
    [InlineData("Title (Colour)", "color")]
    [InlineData("Official Webtoon", "official,webtoon")]
    public void EditionTags_FindsEditionMarkers(string name, string expected)
    {
        Assert.Equal(expected, string.Join(',', MangaContext.EditionTags(name).Order()));
    }

    [Fact]
    public void EditionTags_DifferBetweenNormalAndAdultVersion()
    {
        Assert.False(MangaContext.EditionTags("Destiny Lovers").SetEquals(MangaContext.EditionTags("Destiny Lovers [R18]")));
    }

    // What MangaDex and MangaKatana return for two parts of the same franchise
    private static readonly string[] CapsuleLinks =
    [
        "https://anilist.co/manga/30347", "https://www.anime-planet.com/manga/gacha-gacha", "795",
        "https://www.mangaupdates.com/series.html?id=j0k7owk", "https://myanimelist.net/manga/347"
    ];
    private static readonly string[] SecretLinks =
    [
        "https://anilist.co/manga/30347", "795",
        "https://www.mangaupdates.com/series.html?id=ontttmf", "https://myanimelist.net/manga/347"
    ];
    private static readonly MangaContext.SeriesFacts CapsuleMangaDex =
        new("capsule", "Gacha Gacha ~Capsule~", ["Gacha Gacha", "ガチャガチャ"], CapsuleLinks);
    private static readonly MangaContext.SeriesFacts SecretMangaDex = new("secret", "Gacha Gacha - Secret",
        ["Gacha Gacha", "Gacha Gacha ~Secret~", "Gacha Gacha: The Next Revolution", "ガチャガチャ"], SecretLinks);

    [Fact]
    public void SameSeries_FranchiseLinksAndSharedAltTitlesDoNotMerge()
    {
        Assert.False(MangaContext.SameSeries(CapsuleMangaDex, SecretMangaDex));
        Assert.False(MangaContext.SameSeries(SecretMangaDex, CapsuleMangaDex));
    }

    [Fact]
    public void SameSeries_OtherWebsiteMatchesTheRightPart()
    {
        MangaContext.SeriesFacts secretKatana = new("secret-mk", "Gacha Gacha - Secret", ["Gacha Gacha ~Secret~"], []);
        MangaContext.SeriesFacts capsuleKatana = new("capsule-mk", "Gacha Gacha - Capsule",
            ["Gacha Gacha", "GachaX2", "Secret", "The Next Revolution", "Miniature", "Gacha Gacha: Capsule", "ガチャガチャ"], []);
        Assert.True(MangaContext.SameSeries(SecretMangaDex, secretKatana));
        Assert.False(MangaContext.SameSeries(CapsuleMangaDex, secretKatana));
        Assert.True(MangaContext.SameSeries(CapsuleMangaDex, capsuleKatana));
        Assert.False(MangaContext.SameSeries(SecretMangaDex, capsuleKatana));
    }

    [Fact]
    public void SameSeries_DifferentMangaUpdatesEntriesAreDifferentSeries()
    {
        MangaContext.SeriesFacts a = new("a", "Same Name", [], ["https://www.mangaupdates.com/series.html?id=j0k7owk"]);
        MangaContext.SeriesFacts b = new("b", "Same Name", [], ["https://www.mangaupdates.com/series/ontttmf"]);
        Assert.False(MangaContext.SameSeries(a, b));
    }

    [Fact]
    public void SameSeries_StillMatchesRealDuplicates()
    {
        // Shared MangaUpdates link, different names
        MangaContext.SeriesFacts a = new("a", "Kanojo, Okarishimasu", [], ["https://www.mangaupdates.com/series.html?id=abc12de"]);
        MangaContext.SeriesFacts b = new("b", "Rent-A-Girlfriend", [], ["https://mangaupdates.com/series/abc12de/"]);
        Assert.True(MangaContext.SameSeries(a, b));
        // One lists the other's name as an alternative title
        MangaContext.SeriesFacts c = new("c", "Kanojo, Okarishimasu", ["Rent-A-Girlfriend"], []);
        MangaContext.SeriesFacts d = new("d", "Rent-A-Girlfriend", [], []);
        Assert.True(MangaContext.SameSeries(c, d));
        Assert.True(MangaContext.SameSeries(d, c));
        // Same name, but one is the adult edition
        Assert.False(MangaContext.SameSeries(new("e", "Destiny Lovers", [], []), new("f", "Destiny Lovers [R18]", [], [])));
    }

    [Fact]
    public void MatchSeries_AltTitleMatchIsWeakerThanSameName()
    {
        MangaContext.SeriesFacts library = new("a", "Kanojo, Okarishimasu", ["Rent-A-Girlfriend"], []);
        Assert.Equal(MangaContext.SeriesMatch.AltTitle, MangaContext.MatchSeries(library, new("b", "Rent-A-Girlfriend", [], [])));
        Assert.Equal(MangaContext.SeriesMatch.NameOrLink, MangaContext.MatchSeries(library, new("c", "Kanojo Okarishimasu!", [], [])));
    }

    [Theory]
    [InlineData("Gacha Gacha: Secret", "Gacha Gacha ~Capsule~", true)]
    [InlineData("Gacha Gacha: The Next Revolution", "Gacha Gacha ~Capsule~", true)]
    [InlineData("Gacha Gacha: Capsule", "Gacha Gacha ~Capsule~", false)]
    [InlineData("GachaX2", "Gacha Gacha ~Capsule~", false)]
    [InlineData("GachaGacha", "Gacha Gacha ~Capsule~", false)]
    public void AniListSynonymsOfOtherPartsAreSkipped(string synonym, string seriesName, bool skipped)
    {
        Assert.Equal(skipped, API.ExtraMetadata.ExtraMetadataStore.IsOtherPartTitle(synonym, "Gacha Gacha", seriesName));
    }

    [Fact]
    public void Cleanup_RemovesOnlyAniListSynonymsNamingOtherParts()
    {
        HashSet<string> synonyms = new(["GachaGacha", "GachaX2", "Gacha Gacha: The Next Revolution", "Gacha Gacha: Capsule", "Gacha Gacha: Secret"],
            StringComparer.OrdinalIgnoreCase);
        (string, string)[] altTitles =
        [
            ("a", "Gacha Gacha"), ("b", "GachaX2"), ("c", "Gacha Gacha: Capsule"), ("d", "Gacha Gacha: Secret"),
            ("e", "Gacha Gacha: The Next Revolution"), ("f", "Gacha Gacha - Secret Edition (not from AniList)")
        ];
        List<string> removed = API.Workers.CleanupOtherPartTitlesWorker
            .OtherPartTitles("Gacha Gacha ~Capsule~", "Gacha Gacha", synonyms, altTitles).ToList();
        Assert.Equal(["d", "e"], removed);
    }
}
