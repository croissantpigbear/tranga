using API.Downloads;

namespace Tests;

/// <summary>Noticing chapters that a website (MangaDex) no longer lists</summary>
public class LicenseWatchTests
{
    private record Link(string Chapter, string IdOnSite);

    [Fact]
    public void Missing_FindsChaptersNoLongerListed()
    {
        Link[] known = [new("1", "a"), new("2", "b"), new("3", "c")];
        List<Link> missing = LicenseWatch.Missing(known, l => l.IdOnSite, ["a", "c", "z"]);
        Assert.Equal("2", Assert.Single(missing).Chapter);
    }

    [Fact]
    public void Missing_AllGoneWhenNothingListed()
    {
        Link[] known = [new("1", "a"), new("2", "b")];
        Assert.Equal(2, LicenseWatch.Missing(known, l => l.IdOnSite, []).Count);
    }

    [Fact]
    public void Missing_NothingWhenEverythingListed()
    {
        Link[] known = [new("1", "a")];
        Assert.Empty(LicenseWatch.Missing(known, l => l.IdOnSite, ["a"]));
    }
}
