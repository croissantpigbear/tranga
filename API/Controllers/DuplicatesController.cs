using API.ExtraMetadata;
using API.Library;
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
/// Series in the library that look like the same one (e.g. added twice from different websites)
/// </summary>
[ApiVersion(2)]
[ApiController]
[Route("v{v:apiVersion}/[controller]")]
public class DuplicatesController(MangaContext mangaContext, ExtraMetadataContext extraContext) : ControllerBase
{
    /// <summary>A series in a group of possible duplicates</summary>
    /// <param name="MangaId">Manga.Key</param>
    /// <param name="Name">Series name</param>
    /// <param name="Websites">Websites it's linked to (those set to download marked with *)</param>
    /// <param name="Chapters">Chapters Tranga knows</param>
    /// <param name="Downloaded">Chapters downloaded</param>
    /// <param name="HasLibrary">A download folder is set</param>
    public record DuplicateSeriesDto(string MangaId, string Name, List<string> Websites, int Chapters, int Downloaded, bool HasLibrary);

    /// <summary>Why two series look like the same one</summary>
    public record DuplicatePairDto(string A, string B, List<string> Reasons);

    /// <summary>Series that all look like the same one</summary>
    public record DuplicateGroupDto(List<DuplicateSeriesDto> Series, List<DuplicatePairDto> Pairs);

    /// <summary>Series ids to mark as not duplicates of each other</summary>
    public record IgnoreDuplicatesRequest(List<string> MangaIds);

    /// <summary>
    /// Groups of series that look like the same one
    /// </summary>
    /// <response code="200"></response>
    [HttpGet]
    [ProducesResponseType<List<DuplicateGroupDto>>(Status200OK, "application/json")]
    public async Task<Ok<List<DuplicateGroupDto>>> GetDuplicates()
    {
        CancellationToken ct = HttpContext.RequestAborted;
        var rows = await mangaContext.Mangas.AsNoTracking()
            .Select(m => new
            {
                m.Key, m.Name, m.LibraryId,
                AltTitles = m.AltTitles.Select(a => a.Title).ToList(),
                Links = m.Links.Select(l => l.LinkUrl).ToList(),
                Pages = m.MangaConnectorIds.Select(id => new { id.MangaConnectorName, id.IdOnConnectorSite, id.UseForDownload }).ToList()
            })
            .ToListAsync(ct);
        Dictionary<string, long> muIds = (await extraContext.Entries.AsNoTracking().Select(e => new { e.MangaId, e.Data }).ToListAsync(ct))
            .Select(e => (e.MangaId, Id: ExtraMetadataStore.Parse(e.Data)?.MangaUpdates?.SeriesId))
            .Where(e => e.Id is > 0)
            .ToDictionary(e => e.MangaId, e => e.Id!.Value);

        List<DuplicateFinder.Series> library = rows.Select(r => new DuplicateFinder.Series(r.Key, r.Name, r.AltTitles, r.Links,
                r.Pages.Select(p => (p.MangaConnectorName, p.IdOnConnectorSite)).ToList(),
                muIds.TryGetValue(r.Key, out long mu) ? mu
                : ExtraMetadataFetcher.MangaUpdatesIdFromLinks(r.Links.Select(l => new Link("", l)))))
            .ToList();
        List<DuplicateFinder.Pair> pairs = DuplicateFinder.FindPairs(library, DuplicateFinder.Ignored());
        if (pairs.Count == 0)
            return TypedResults.Ok(new List<DuplicateGroupDto>());

        List<string> involved = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToList();
        var counts = await mangaContext.Chapters.AsNoTracking()
            .Where(c => involved.Contains(c.ParentMangaId))
            .GroupBy(c => c.ParentMangaId)
            .Select(g => new { MangaId = g.Key, Chapters = g.Count(), Downloaded = g.Count(c => c.Downloaded) })
            .ToDictionaryAsync(x => x.MangaId, ct);
        Dictionary<string, DuplicateSeriesDto> series = rows.Where(r => involved.Contains(r.Key)).ToDictionary(r => r.Key, r =>
            new DuplicateSeriesDto(r.Key, r.Name,
                r.Pages.Select(p => p.UseForDownload ? $"{p.MangaConnectorName} *" : p.MangaConnectorName).ToList(),
                counts.TryGetValue(r.Key, out var c) ? c.Chapters : 0, counts.TryGetValue(r.Key, out var d) ? d.Downloaded : 0,
                r.LibraryId is not null));

        List<DuplicateGroupDto> groups = DuplicateFinder.Group(pairs)
            .Select(keys => new DuplicateGroupDto(
                keys.Select(k => series[k]).OrderByDescending(s => s.Downloaded).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                pairs.Where(p => keys.Contains(p.A)).Select(p => new DuplicatePairDto(p.A, p.B, p.Reasons)).ToList()))
            .OrderBy(g => g.Series[0].Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return TypedResults.Ok(groups);
    }

    /// <summary>
    /// Marks series as not duplicates of each other (they won't be listed together again)
    /// </summary>
    /// <response code="200"></response>
    /// <response code="400">Fewer than two series</response>
    [HttpPost("Ignore")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status400BadRequest, "text/plain")]
    public Results<Ok, BadRequest<string>> Ignore([FromBody] IgnoreDuplicatesRequest request)
    {
        if (request.MangaIds.Distinct().Count() < 2)
            return TypedResults.BadRequest("Give at least two series.");
        DuplicateFinder.Ignore(request.MangaIds);
        return TypedResults.Ok();
    }
}
