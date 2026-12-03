using API.MangaConnectors;
using API.Naming;
using API.Schema.MangaContext;
using log4net;
using Microsoft.EntityFrameworkCore;

namespace API.Downloads;

/// <summary>
/// Looks for a series on the websites it isn't linked to yet, and how far each has it: for series whose translation
/// looks dropped or whose websites are behind. A website's result only counts if it passes the same checks as adding a
/// series (<see cref="MangaContext.MatchSeries"/>), so other parts of a franchise aren't offered.
/// </summary>
public static class ElsewhereFinder
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ElsewhereFinder));
    private static readonly TimeSpan PerWebsite = TimeSpan.FromSeconds(45);

    /// <param name="Website">MangaConnector name</param>
    /// <param name="Name">The series' name there</param>
    /// <param name="IdOnSite">Its id there</param>
    /// <param name="Url">Its page</param>
    /// <param name="HighestChapter">Highest chapter there</param>
    /// <param name="Chapters">Chapters there (in the download language)</param>
    public record Alternative(string Website, string Name, string IdOnSite, string? Url, double? HighestChapter, int Chapters);

    public static async Task<List<Alternative>?> Find(MangaContext context, string mangaId, CancellationToken ct)
    {
        if (await context.MangaWithMetadata().AsNoTracking().Include(m => m.MangaConnectorIds)
                .FirstOrDefaultAsync(m => m.Key == mangaId, ct) is not { } manga)
            return null;

        HashSet<string> linked = manga.MangaConnectorIds.Select(id => id.MangaConnectorName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<MangaConnector> websites = Tranga.MangaConnectors
            .Where(c => c.Enabled && c is not Global && !linked.Contains(c.Name))
            .ToList();
        string[] queries = new[] { manga.Name, NamingFormatter.EnglishTitle(manga) }
            .Concat(manga.AltTitles.Select(a => a.Title))
            .OfType<string>().Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        MangaContext.SeriesFacts series = new(manga.Key, manga.Name, manga.AltTitles.Select(a => a.Title).ToList(),
            manga.Links.Select(l => l.LinkUrl).ToList());
        string language = Tranga.Settings.DownloadLanguage;

        using SemaphoreSlim gate = new(4);
        Task<Alternative?>[] tasks = websites.Select(async site =>
        {
            await gate.WaitAsync(ct);
            try
            {
                Task<Alternative?> work = Task.Run(() => Search(site, queries, series, language), ct);
                return await Task.WhenAny(work, Task.Delay(PerWebsite, ct)) == work ? await work : null;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Debug($"Looking for {manga.Name} on {site.Name} failed: {e.Message}");
                return null;
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();
        Alternative?[] found = await Task.WhenAll(tasks);
        return found.OfType<Alternative>().OrderByDescending(a => a.HighestChapter ?? 0).ThenBy(a => a.Website).ToList();
    }

    private static Alternative? Search(MangaConnector site, string[] queries, MangaContext.SeriesFacts series, string language)
    {
        foreach (string query in queries)
        {
            (Manga Manga, MangaConnectorId<Manga> Id)[] results;
            try
            {
                results = site.SearchManga(query);
            }
            catch (Exception e)
            {
                Log.Debug($"Search on {site.Name} for \"{query}\" failed: {e.Message}");
                continue;
            }
            foreach ((Manga candidate, MangaConnectorId<Manga> id) in results)
            {
                MangaContext.SeriesFacts facts = new(candidate.Key, candidate.Name, candidate.AltTitles.Select(a => a.Title).ToList(),
                    candidate.Links.Select(l => l.LinkUrl).ToList());
                if (MangaContext.MatchSeries(series, facts) == MangaContext.SeriesMatch.None)
                    continue;
                (Chapter Chapter, MangaConnectorId<Chapter> Id)[] chapters;
                try
                {
                    chapters = site.GetChapters(id, language);
                }
                catch (Exception e)
                {
                    Log.Debug($"Chapters of {candidate.Name} on {site.Name} failed: {e.Message}");
                    chapters = [];
                }
                double? highest = chapters.Select(c => TranslationCheck.HighestNumber(c.Chapter.ChapterNumber)).Max();
                return new Alternative(site.Name, candidate.Name, id.IdOnConnectorSite, id.WebsiteUrl, highest, chapters.Length);
            }
        }
        return null;
    }
}
