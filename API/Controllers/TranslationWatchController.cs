using API.Downloads;
using API.ExtraMetadata;
using API.Schema.ExtraMetadataContext;
using API.Schema.MangaContext;
using Asp.Versioning;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Microsoft.AspNetCore.Http.StatusCodes;
// ReSharper disable InconsistentNaming

namespace API.Controllers;

/// <summary>
/// Series whose translation looks dropped: Japan is well ahead and no translated chapter has come out for months.
/// Checked about once a week per downloading series (Settings → Schedules → "Check for dropped translations").
/// </summary>
[ApiVersion(2)]
[ApiController]
[Route("v{v:apiVersion}/[controller]")]
public class TranslationWatchController(MangaContext mangaContext, ExtraMetadataContext extraContext) : ControllerBase
{
    /// <summary>What's known about a series' translation</summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <param name="MangaName">Series name</param>
    /// <param name="Verdict">Dropped (probably dropped by translators), Behind (newer chapters are translated somewhere
    /// your websites don't have) or None</param>
    /// <param name="Reason">Plain-language explanation</param>
    /// <param name="OriginalStatus">MangaUpdates' status in Japan, e.g. "80 Volumes (Ongoing)"</param>
    /// <param name="OriginalState">ongoing, complete, hiatus, cancelled or null</param>
    /// <param name="OriginalChapters">Chapters out in Japan</param>
    /// <param name="OriginalChaptersEstimated">Estimated from the number of volumes</param>
    /// <param name="TranslatedChapter">Highest translated chapter anywhere</param>
    /// <param name="TrangaChapter">Highest chapter on the series' websites in Tranga</param>
    /// <param name="Gap">Chapters Japan is ahead</param>
    /// <param name="LastTranslationUtc">Newest translated chapter</param>
    /// <param name="LastTranslationBy">Who released it (if known)</param>
    /// <param name="MonthsSinceTranslation">Months since then</param>
    /// <param name="MangaUpdatesUrl">The series on MangaUpdates</param>
    /// <param name="CheckedUtc">Last check</param>
    /// <param name="DroppedSinceUtc">When it first looked dropped</param>
    /// <param name="Dismissed">The warning was hidden</param>
    /// <param name="Alternatives">Other websites found to have the series, with how far they are</param>
    /// <param name="AlternativesCheckedUtc">When other websites were last searched</param>
    public record TranslationWatchDto(string MangaId, string MangaName, string Verdict, string Reason, string? OriginalStatus,
        string? OriginalState, double? OriginalChapters, bool OriginalChaptersEstimated, double? TranslatedChapter, double? TrangaChapter,
        double? Gap, DateTime? LastTranslationUtc, string? LastTranslationBy, double? MonthsSinceTranslation, string? MangaUpdatesUrl,
        DateTime CheckedUtc, DateTime? DroppedSinceUtc, bool Dismissed, List<ElsewhereFinder.Alternative> Alternatives,
        DateTime? AlternativesCheckedUtc);

    /// <summary>A website to add to a series</summary>
    /// <param name="Website">MangaConnector name</param>
    /// <param name="IdOnSite">The series' id on that website</param>
    /// <param name="Url">Its page</param>
    public record AddWebsiteRequest(string Website, string IdOnSite, string? Url);

    /// <summary>Settings (leave a value out to keep it)</summary>
    /// <param name="Enabled">Check series automatically</param>
    /// <param name="MonthsWithoutRelease">No translated chapter for this many months…</param>
    /// <param name="ChapterGap">…while Japan is at least this many chapters ahead</param>
    public record TranslationWatchSettingsRequest(bool? Enabled, int? MonthsWithoutRelease, int? ChapterGap);

    private static TranslationWatchDto ToDto(string mangaId, string name, TranslationWatch.Entry e, TranslationWatch.Settings s)
    {
        TranslationWatch.Assessment a = TranslationWatch.Assess(e, s, DateTime.UtcNow);
        return new TranslationWatchDto(mangaId, name, a.Verdict.ToString(), a.Reason, e.OriginalStatus, e.OriginalState, a.OriginalChapters,
            a.OriginalChaptersEstimated, a.TranslatedChapter, e.TrangaChapter, a.Gap, e.LastTranslationUtc, e.LastTranslationBy,
            a.MonthsSinceTranslation is { } m ? Math.Round(m, 1) : null, e.MangaUpdatesUrl, e.CheckedUtc,
            a.Verdict == TranslationWatch.Verdict.Dropped ? e.DroppedSinceUtc : null, e.Dismissed, e.Alternatives ?? [],
            e.AlternativesCheckedUtc);
    }

    /// <summary>
    /// Series whose translation looks dropped (and, with includeBehind, those whose websites are behind other translations)
    /// </summary>
    /// <param name="includeDismissed">Also those whose warning was hidden</param>
    /// <param name="includeBehind">Also series where newer chapters are translated somewhere your websites don't have</param>
    /// <response code="200"></response>
    [HttpGet]
    [ProducesResponseType<List<TranslationWatchDto>>(Status200OK, "application/json")]
    public async Task<Ok<List<TranslationWatchDto>>> GetAll([FromQuery] bool includeDismissed = false, [FromQuery] bool includeBehind = false)
    {
        TranslationWatch.Settings settings = TranslationWatch.GetSettings();
        Dictionary<string, TranslationWatch.Entry> all = TranslationWatch.All();
        List<string> ids = all.Keys.ToList();
        Dictionary<string, string> names = await mangaContext.Mangas.AsNoTracking().Where(m => ids.Contains(m.Key))
            .ToDictionaryAsync(m => m.Key, m => m.Name, HttpContext.RequestAborted);
        List<TranslationWatchDto> list = all
            .Where(kv => names.ContainsKey(kv.Key))
            .Select(kv => ToDto(kv.Key, names[kv.Key], kv.Value, settings))
            .Where(d => d.Verdict == nameof(TranslationWatch.Verdict.Dropped) || (includeBehind && d.Verdict == nameof(TranslationWatch.Verdict.Behind)))
            .Where(d => includeDismissed || !d.Dismissed)
            .OrderBy(d => d.Dismissed).ThenBy(d => d.MangaName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return TypedResults.Ok(list);
    }

    /// <summary>
    /// What's known about one series' translation (204 if it hasn't been checked yet)
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200"></response>
    /// <response code="204">Not checked yet</response>
    [HttpGet("{MangaId}")]
    [ProducesResponseType<TranslationWatchDto>(Status200OK, "application/json")]
    [ProducesResponseType(Status204NoContent)]
    public async Task<Results<Ok<TranslationWatchDto>, NoContent>> Get(string MangaId)
    {
        if (TranslationWatch.Get(MangaId) is not { } entry
            || await mangaContext.Mangas.AsNoTracking().Where(m => m.Key == MangaId).Select(m => m.Name)
                .FirstOrDefaultAsync(HttpContext.RequestAborted) is not { } name)
            return TypedResults.NoContent();
        return TypedResults.Ok(ToDto(MangaId, name, entry, TranslationWatch.GetSettings()));
    }

    /// <summary>
    /// Checks one series now
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200">Checked; the result</response>
    /// <response code="404">The series doesn't exist</response>
    /// <response code="409">The series isn't on MangaUpdates (or Tranga doesn't know which entry it is)</response>
    /// <response code="503">MangaUpdates couldn't be reached</response>
    [HttpPost("{MangaId}/Check")]
    [ProducesResponseType<TranslationWatchDto>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType<string>(Status409Conflict, "text/plain")]
    [ProducesResponseType<string>(Status503ServiceUnavailable, "text/plain")]
    public async Task<Results<Ok<TranslationWatchDto>, NotFound<string>, Conflict<string>, ProblemHttpResult>> Check(string MangaId)
    {
        CancellationToken ct = HttpContext.RequestAborted;
        TranslationCheck.Outcome outcome;
        try
        {
            outcome = await TranslationCheck.CheckOne(mangaContext, extraContext, MangaId, ct);
        }
        catch (ExtraMetadataFetcher.SourceUnavailableException e)
        {
            return TypedResults.Problem($"MangaUpdates couldn't be reached: {e.Message}", statusCode: Status503ServiceUnavailable);
        }
        switch (outcome)
        {
            case TranslationCheck.Outcome.NotFound:
                return TypedResults.NotFound(nameof(MangaId));
            case TranslationCheck.Outcome.NoMangaUpdates:
                return TypedResults.Conflict("Tranga doesn't know this series' MangaUpdates entry, so it can't compare it with Japan.");
        }
        string name = await mangaContext.Mangas.AsNoTracking().Where(m => m.Key == MangaId).Select(m => m.Name).FirstAsync(ct);
        return TypedResults.Ok(ToDto(MangaId, name, TranslationWatch.Get(MangaId)!, TranslationWatch.GetSettings()));
    }

    /// <summary>
    /// Searches the websites the series isn't on yet, and how far each has it (can take a minute)
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200">The websites that have it, furthest first</response>
    /// <response code="404">The series doesn't exist</response>
    [HttpPost("{MangaId}/FindElsewhere")]
    [ProducesResponseType<List<ElsewhereFinder.Alternative>>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<List<ElsewhereFinder.Alternative>>, NotFound<string>>> FindElsewhere(string MangaId)
    {
        if (await ElsewhereFinder.Find(mangaContext, MangaId, HttpContext.RequestAborted) is not { } found)
            return TypedResults.NotFound(nameof(MangaId));
        TranslationWatch.SetAlternatives(MangaId, found);
        return TypedResults.Ok(found);
    }

    /// <summary>
    /// Adds a website to the series (set to download if the series has a download folder) and checks it for chapters
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <param name="request"></param>
    /// <response code="200">Added</response>
    /// <response code="404">The series or the website doesn't exist</response>
    /// <response code="409">The series is already on that website</response>
    [HttpPost("{MangaId}/AddWebsite")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType<string>(Status409Conflict, "text/plain")]
    public async Task<Results<Ok, NotFound<string>, Conflict<string>, ProblemHttpResult>> AddWebsite(string MangaId, [FromBody] AddWebsiteRequest request)
    {
        CancellationToken ct = HttpContext.RequestAborted;
        if (await mangaContext.Mangas.Include(m => m.MangaConnectorIds).FirstOrDefaultAsync(m => m.Key == MangaId, ct) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        if (!Tranga.TryGetMangaConnector(request.Website, out API.MangaConnectors.MangaConnector? site))
            return TypedResults.NotFound(nameof(request.Website));
        if (manga.MangaConnectorIds.Any(id => id.MangaConnectorName == site.Name))
            return TypedResults.Conflict($"The series is already on {site.Name}.");
        MangaConnectorId<Manga> id = new(manga, site.Name, request.IdOnSite, request.Url, manga.LibraryId is not null);
        manga.MangaConnectorIds.Add(id);
        if (await mangaContext.Sync(ct, GetType(), "Add website") is { success: false } e)
            return TypedResults.Problem(e.exceptionMessage, statusCode: Status500InternalServerError);
        TranslationWatch.RemoveAlternative(MangaId, site.Name);
        Tranga.AddWorker(new API.Workers.MangaDownloadWorkers.RetrieveMangaChaptersFromMangaconnectorWorker(id, Tranga.Settings.DownloadLanguage));
        return TypedResults.Ok();
    }

    /// <summary>
    /// Hides a series' warning (it shows again if the series stops looking dropped and later does again)
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200"></response>
    /// <response code="404">Nothing known about this series</response>
    [HttpPost("{MangaId}/Dismiss")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public Results<Ok, NotFound<string>> Dismiss(string MangaId) =>
        TranslationWatch.Dismiss(MangaId) ? TypedResults.Ok() : TypedResults.NotFound(nameof(MangaId));

    /// <summary>
    /// The settings
    /// </summary>
    /// <response code="200"></response>
    [HttpGet("Settings")]
    [ProducesResponseType<TranslationWatch.Settings>(Status200OK, "application/json")]
    public Ok<TranslationWatch.Settings> GetSettings() => TypedResults.Ok(TranslationWatch.GetSettings());

    /// <summary>
    /// Changes the settings
    /// </summary>
    /// <response code="200">The new settings</response>
    [HttpPut("Settings")]
    [ProducesResponseType<TranslationWatch.Settings>(Status200OK, "application/json")]
    public Ok<TranslationWatch.Settings> PutSettings([FromBody] TranslationWatchSettingsRequest request) =>
        TypedResults.Ok(TranslationWatch.UpdateSettings(request.Enabled, request.MonthsWithoutRelease, request.ChapterGap));
}
