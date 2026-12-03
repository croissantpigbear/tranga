using API.Downloads;

namespace Tests;

public class TranslationWatchTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TranslationWatch.Settings Defaults = new();

    [Theory]
    [InlineData("116 Volumes (Ongoing)  \n", 116, null, "ongoing")]
    [InlineData("120 Chapters (Complete)", null, 120, "complete")]
    [InlineData("3 Volumes (Hiatus)\n+ 2 Extras", 3, null, "hiatus")]
    [InlineData("14 Volumes (Complete) + 5 Chapters (Ongoing)", 14, 5, "ongoing")]
    [InlineData("2 Volumes (Cancelled)", 2, null, "cancelled")]
    [InlineData("Ongoing", null, null, "ongoing")]
    [InlineData("", null, null, null)]
    public void ParsesMangaUpdatesStatus(string status, int? volumes, int? chapters, string? state)
    {
        (int? v, int? c, string? s) = TranslationWatch.ParseOriginalStatus(status);
        Assert.Equal(volumes, v);
        Assert.Equal(chapters, c);
        Assert.Equal(state, s);
    }

    [Fact]
    public void ChaptersPerVolume_FromTheHighestVolume()
    {
        Assert.Equal(10.5, TranslationWatch.ChaptersPerVolume([(1, 1), (95, 9), (105, 10), (100, 10)]));
        Assert.Null(TranslationWatch.ChaptersPerVolume([(5, 0), (6, 1)]));
    }

    [Theory]
    [InlineData("830-831", 831.0)]
    [InlineData("12.5", 12.5)]
    [InlineData("Omake", null)]
    public void HighestNumber(string text, double? expected) => Assert.Equal(expected, TranslationCheck.HighestNumber(text));

    [Fact]
    public void Kingdom_JapanFarAheadAndNoReleaseForAYear_IsDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalStatus = "80 Volumes (Ongoing)", OriginalState = "ongoing", OriginalVolumes = 80, ChaptersPerVolume = 10.8,
            TrangaChapter = 820, TranslatedElsewhereChapter = 832, LastTranslationUtc = new DateTime(2025, 11, 10, 0, 0, 0, DateTimeKind.Utc)
        };
        TranslationWatch.Assessment a = TranslationWatch.Assess(e, Defaults, Now);
        Assert.Equal(TranslationWatch.Verdict.Dropped, a.Verdict);
        Assert.True(a.OriginalChaptersEstimated);
        Assert.Equal(864, a.OriginalChapters);
        Assert.Equal(32, a.Gap);
    }

    [Fact]
    public void RecentRelease_IsNotDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "ongoing", OriginalChapters = 150, TrangaChapter = 100, LastTranslationUtc = Now.AddDays(-20)
        };
        Assert.Equal(TranslationWatch.Verdict.None, TranslationWatch.Assess(e, Defaults, Now).Verdict);
    }

    [Fact]
    public void SmallGap_IsNotDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "ongoing", OriginalChapters = 105, TrangaChapter = 100, LastTranslationUtc = Now.AddMonths(-5)
        };
        Assert.Equal(TranslationWatch.Verdict.None, TranslationWatch.Assess(e, Defaults, Now).Verdict);
        Assert.Equal(TranslationWatch.Verdict.Dropped,
            TranslationWatch.Assess(e, new TranslationWatch.Settings { ChapterGap = 5 }, Now).Verdict);
    }

    [Fact]
    public void HiatusInJapan_IsNeverDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "hiatus", OriginalChapters = 300, TrangaChapter = 100, LastTranslationUtc = Now.AddYears(-2)
        };
        Assert.Equal(TranslationWatch.Verdict.None, TranslationWatch.Assess(e, Defaults, Now).Verdict);
    }

    [Fact]
    public void FinishedAndCaughtUp_IsNotDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "complete", OriginalChapters = 120, TrangaChapter = 120, LastTranslationUtc = Now.AddYears(-3)
        };
        Assert.Equal(TranslationWatch.Verdict.None, TranslationWatch.Assess(e, Defaults, Now).Verdict);
    }

    [Fact]
    public void FinishedInJapanButTranslationStopped_IsDropped()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "complete", OriginalChapters = 120, TrangaChapter = 64, LastTranslationUtc = Now.AddYears(-1)
        };
        Assert.Equal(TranslationWatch.Verdict.Dropped, TranslationWatch.Assess(e, Defaults, Now).Verdict);
    }

    [Fact]
    public void UnknownChapterCount_NeedsTwiceAsLong()
    {
        TranslationWatch.Entry e = new() { OriginalState = "ongoing", TrangaChapter = 40, LastTranslationUtc = Now.AddMonths(-4) };
        Assert.Equal(TranslationWatch.Verdict.None, TranslationWatch.Assess(e, Defaults, Now).Verdict);
        e.LastTranslationUtc = Now.AddMonths(-7);
        Assert.Equal(TranslationWatch.Verdict.Dropped, TranslationWatch.Assess(e, Defaults, Now).Verdict);
    }

    [Fact]
    public void TranslatedFurtherElsewhere_IsBehind()
    {
        TranslationWatch.Entry e = new()
        {
            OriginalState = "ongoing", OriginalChapters = 60, TrangaChapter = 40, TranslatedElsewhereChapter = 55,
            LastTranslationUtc = Now.AddDays(-10), LastTranslationBy = "Some Scans"
        };
        TranslationWatch.Assessment a = TranslationWatch.Assess(e, Defaults, Now);
        Assert.Equal(TranslationWatch.Verdict.Behind, a.Verdict);
        Assert.Contains("Some Scans", a.Reason);
    }
}
