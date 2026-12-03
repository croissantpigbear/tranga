using System.Globalization;
using System.Text.RegularExpressions;
using API.ExtraMetadata;
using API.Schema.ExtraMetadataContext;
using API.Schema.MangaContext;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace API.Downloads;

/// <summary>
/// Gathers the facts <see cref="TranslationWatch"/> needs for one series: how far Japan is (MangaUpdates' status in
/// country of origin, or AniList's chapter count of a finished series), how far the translation is (Tranga's chapters
/// and MangaUpdates' latest release) and when a translated chapter last came out (MangaUpdates' releases by any group,
/// and new chapters Tranga found).
/// </summary>
public static class TranslationCheck
{
    public enum Outcome { Checked, NewlyDropped, NoMangaUpdates, NotFound }

    private static readonly Regex NumberRex = new(@"\d+(?:\.\d+)?", RegexOptions.Compiled);

    /// <summary>Highest number in a chapter text ("830-831" → 831, "Omake" → null)</summary>
    internal static double? HighestNumber(string? text) => text is null ? null
        : NumberRex.Matches(text).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).DefaultIfEmpty().Max() is > 0 and var n ? n : null;

    /// <exception cref="ExtraMetadataFetcher.SourceUnavailableException">MangaUpdates couldn't be reached</exception>
    public static async Task<Outcome> CheckOne(MangaContext mangaContext, ExtraMetadataContext extraContext, string mangaId, CancellationToken ct)
    {
        if (await mangaContext.Mangas.AsNoTracking().Include(m => m.Links).FirstOrDefaultAsync(m => m.Key == mangaId, ct) is not { } manga)
            return Outcome.NotFound;

        ExtraMetadataData? extra = await extraContext.Entries.AsNoTracking().Where(e => e.MangaId == mangaId)
            .Select(e => e.Data).FirstOrDefaultAsync(ct) is { } json ? ExtraMetadataStore.Parse(json) : null;
        long? muId = extra?.MangaUpdates?.SeriesId is > 0 and var id ? id : ExtraMetadataFetcher.MangaUpdatesIdFromLinks(manga.Links);
        if (muId is null)
            return Outcome.NoMangaUpdates;

        TranslationWatch.Entry found = new() { CheckedUtc = DateTime.UtcNow };

        // Japan: MangaUpdates' status in country of origin
        if (await ExtraMetadataFetcher.MangaUpdates(HttpMethod.Get, $"series/{muId}", null, ct) is JObject series)
        {
            found.MangaUpdatesUrl = series["url"]?.Value<string>();
            found.OriginalStatus = series["status"]?.Value<string>()?.Trim();
            (int? originalVolumes, int? originalChapters, string? state) = TranslationWatch.ParseOriginalStatus(found.OriginalStatus);
            found.OriginalVolumes = originalVolumes;
            found.OriginalChapters = originalChapters;
            found.OriginalState = state ?? (series["completed"]?.Type == JTokenType.Boolean && series["completed"]!.Value<bool>() ? "complete" : null);
            found.TranslatedElsewhereChapter = series["latest_chapter"]?.Type is JTokenType.Integer or JTokenType.Float
                && series["latest_chapter"]!.Value<double>() > 0 ? series["latest_chapter"]!.Value<double>() : null;
        }
        else
            return Outcome.NoMangaUpdates;

        // A finished series' chapter count from AniList (it only has one once the series has ended)
        if (found.OriginalChapters is null && extra?.AniList is { Status: "FINISHED", Chapters: > 0 } al)
        {
            found.OriginalChapters = al.Chapters;
            found.OriginalState ??= "complete";
        }

        // Newest translated release by any group
        if (await ExtraMetadataFetcher.MangaUpdates(HttpMethod.Post, "releases/search",
                new { search = muId.Value.ToString(CultureInfo.InvariantCulture), search_type = "series", orderby = "date", asc = "desc", perpage = 10 },
                ct) is JObject releases)
        {
            foreach (JToken record in (releases["results"] as JArray ?? new JArray()).Select(r => r["record"]).OfType<JToken>())
            {
                if (!DateTime.TryParseExact(record["release_date"]?.Value<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime date) || date > DateTime.UtcNow.AddDays(2))
                    continue;
                if (found.LastTranslationUtc is null || date > found.LastTranslationUtc)
                {
                    found.LastTranslationUtc = date;
                    found.LastTranslationBy = string.Join(", ", (record["groups"] as JArray ?? new JArray()).Select(g => g["name"]?.Value<string>()).OfType<string>());
                    if (found.LastTranslationBy.Length == 0)
                        found.LastTranslationBy = null;
                }
                if (HighestNumber(record["chapter"]?.Value<string>()) is { } ch && ch > (found.TranslatedElsewhereChapter ?? 0))
                    found.TranslatedElsewhereChapter = ch;
            }
        }

        // Tranga's own chapters
        List<(string Number, int? Volume)> chapters = (await mangaContext.Chapters.AsNoTracking()
                .Where(c => c.ParentMangaId == mangaId)
                .Select(c => new { c.ChapterNumber, c.VolumeNumber })
                .ToListAsync(ct))
            .Select(c => (c.ChapterNumber, c.VolumeNumber)).ToList();
        List<(double Chapter, int Volume)> numbered = chapters
            .Select(c => (Chapter: HighestNumber(c.Number) ?? 0, Volume: c.Volume ?? 0))
            .Where(c => c.Chapter > 0).ToList();
        found.TrangaChapter = numbered.Count > 0 ? numbered.Max(c => c.Chapter) : null;
        found.ChaptersPerVolume = TranslationWatch.ChaptersPerVolume(numbered);

        // New chapters Tranga found count as translated releases too (websites MangaUpdates doesn't follow)
        if (ReleaseLog.All().Where(e => e.MangaId == mangaId).Select(e => (DateTime?)e.FoundUtc).DefaultIfEmpty().Max() is { } foundUtc
            && (found.LastTranslationUtc is null || foundUtc > found.LastTranslationUtc))
        {
            found.LastTranslationUtc = foundUtc;
            found.LastTranslationBy = null;
        }

        return TranslationWatch.Store(mangaId, found) ? Outcome.NewlyDropped : Outcome.Checked;
    }
}
