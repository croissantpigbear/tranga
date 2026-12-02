using API.Downloads;
using API.Schema.MangaContext;
using Asp.Versioning;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Microsoft.AspNetCore.Http.StatusCodes;
// ReSharper disable InconsistentNaming

namespace API.Controllers;

/// <summary>
/// Series whose fan translations are likely going away: officially licensed in English, or with chapters removed from
/// MangaDex. Checked daily (official releases) and at every chapter check (removed chapters).
/// </summary>
[ApiVersion(2)]
[ApiController]
[Route("v{v:apiVersion}/[controller]")]
public class LicenseWatchController(MangaContext context) : ControllerBase
{
    /// <summary>A series with an official English release or chapters removed from MangaDex</summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <param name="MangaName">Series name</param>
    /// <param name="OfficialUrl">Official English release (publisher or app), if known</param>
    /// <param name="LicensedSinceUtc">When Tranga noticed the official release</param>
    /// <param name="RemovedChapters">Chapters no longer on MangaDex</param>
    /// <param name="RemovedNotDownloaded">Of those, how many weren't downloaded</param>
    /// <param name="RemovedSinceUtc">When Tranga first noticed removed chapters</param>
    /// <param name="OtherWebsites">Other websites the series downloads from (empty: MangaDex only)</param>
    /// <param name="Dismissed">The warning was hidden</param>
    public record LicenseWatchDto(string MangaId, string MangaName, string? OfficialUrl, DateTime? LicensedSinceUtc,
        int RemovedChapters, int RemovedNotDownloaded, DateTime? RemovedSinceUtc, List<string> OtherWebsites, bool Dismissed);

    private async Task<List<LicenseWatchDto>> List(string? mangaId, CancellationToken ct)
    {
        Dictionary<string, LicenseWatch.Entry> all = LicenseWatch.All();
        if (mangaId is not null)
            all = all.Where(kv => kv.Key == mangaId).ToDictionary(kv => kv.Key, kv => kv.Value);
        if (all.Count == 0)
            return [];
        List<string> ids = all.Keys.ToList();
        var mangas = await context.Mangas
            .Where(m => ids.Contains(m.Key))
            .Select(m => new
            {
                m.Key, m.Name,
                Others = m.MangaConnectorIds.Where(id => id.UseForDownload && id.MangaConnectorName != "MangaDex")
                    .Select(id => id.MangaConnectorName).ToList()
            })
            .ToListAsync(ct);
        return mangas
            .Select(m =>
            {
                LicenseWatch.Entry e = all[m.Key];
                return new LicenseWatchDto(m.Key, m.Name, e.OfficialUrl, e.LicensedSinceUtc, e.RemovedChapters, e.RemovedNotDownloaded,
                    e.RemovedSinceUtc, m.Others, e.Dismissed);
            })
            .OrderBy(x => x.Dismissed).ThenBy(x => x.MangaName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Every series with an official English release or chapters removed from MangaDex
    /// </summary>
    /// <param name="includeDismissed">Also those whose warning was hidden</param>
    /// <response code="200"></response>
    [HttpGet]
    [ProducesResponseType<List<LicenseWatchDto>>(Status200OK, "application/json")]
    public async Task<Ok<List<LicenseWatchDto>>> GetAll([FromQuery] bool includeDismissed = false)
    {
        List<LicenseWatchDto> list = await List(null, HttpContext.RequestAborted);
        return TypedResults.Ok(includeDismissed ? list : list.Where(x => !x.Dismissed).ToList());
    }

    /// <summary>
    /// One series' entry (204 if there's nothing to warn about)
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200"></response>
    /// <response code="204">Nothing known</response>
    [HttpGet("{MangaId}")]
    [ProducesResponseType<LicenseWatchDto>(Status200OK, "application/json")]
    [ProducesResponseType(Status204NoContent)]
    public async Task<Results<Ok<LicenseWatchDto>, NoContent>> Get(string MangaId) =>
        (await List(MangaId, HttpContext.RequestAborted)).FirstOrDefault() is { } entry
            ? TypedResults.Ok(entry)
            : TypedResults.NoContent();

    /// <summary>
    /// Hides a series' warning (it shows again if more chapters are removed later)
    /// </summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <response code="200"></response>
    /// <response code="404">Nothing known about this series</response>
    [HttpPost("{MangaId}/Dismiss")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public Results<Ok, NotFound<string>> Dismiss(string MangaId) =>
        LicenseWatch.Dismiss(MangaId) ? TypedResults.Ok() : TypedResults.NotFound(nameof(MangaId));
}
