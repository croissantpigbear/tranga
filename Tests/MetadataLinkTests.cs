using API.ExtraMetadata;

namespace Tests;

public class MetadataLinkTests
{
    [Theory]
    [InlineData("https://www.mangaupdates.com/series/j0k7owk/gacha-gacha-capsule", "MangaUpdates")]
    [InlineData("https://anilist.co/manga/30347/Gacha-Gacha/", "AniList")]
    [InlineData("https://myanimelist.net/manga/347/Gacha_Gacha", "MyAnimeList")]
    [InlineData("https://mangadex.org/title/5b4d6af1-7633-4c86-b8b4-6d9d09f598dc", null)]
    [InlineData("https://anilist.co/user/someone", null)]
    public void RecognisesMetadataLinks(string url, string? source) => Assert.Equal(source, MetadataLinkResolver.SourceOf(url));
}
