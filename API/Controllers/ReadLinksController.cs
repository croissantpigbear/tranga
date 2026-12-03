using API.Naming;
using API.Schema.LibraryContext;
using API.Schema.LibraryContext.LibraryConnectors;
using API.Schema.MangaContext;
using Asp.Versioning;
using log4net;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Microsoft.AspNetCore.Http.StatusCodes;
// ReSharper disable InconsistentNaming

namespace API.Controllers;

/// <summary>
/// Links to a series on the reading servers (Kavita / Komga) set up under Libraries
/// </summary>
[ApiVersion(2)]
[ApiController]
[Route("v{v:apiVersion}/[controller]")]
public class ReadLinksController(LibraryContext libraryContext, MangaContext mangaContext) : ControllerBase
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ReadLinksController));

    /// <summary>A link to the series on a reading server</summary>
    /// <param name="Type">Kavita or Komga</param>
    /// <param name="Label">Button text</param>
    /// <param name="Url">Where the button goes</param>
    /// <param name="Exact">The link opens the series itself (otherwise the server's home page or a search)</param>
    public record ReadLinkDto(string Type, string Label, string Url, bool Exact);

    /// <summary>
    /// Links to this series on each reading server. For Kavita the series is looked up, so the link opens it directly;
    /// if Kavita doesn't have it (yet), the link opens Kavita's home page.
    /// </summary>
    /// <param name="MangaId">Key of the Manga</param>
    /// <response code="200"></response>
    /// <response code="404">The Manga doesn't exist</response>
    [HttpGet("{MangaId}")]
    [ProducesResponseType<List<ReadLinkDto>>(Status200OK, "application/json")]
    [ProducesResponseType(Status404NotFound)]
    public async Task<Results<Ok<List<ReadLinkDto>>, NotFound>> GetReadLinks(string MangaId)
    {
        CancellationToken ct = HttpContext.RequestAborted;
        if (await mangaContext.Mangas.AsNoTracking().Include(m => m.AltTitles).FirstOrDefaultAsync(m => m.Key == MangaId, ct) is not { } manga)
            return TypedResults.NotFound();

        string[] titles = new[] { manga.Name, NamingFormatter.EnglishTitle(manga), manga.DirectoryName }
            .Concat(manga.AltTitles.Select(a => a.Title))
            .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).Distinct().ToArray();

        List<ReadLinkDto> links = [];
        foreach (LibraryConnector connector in await libraryContext.LibraryConnectors.AsNoTracking().ToListAsync(ct))
        {
            string baseUrl = connector.BaseUrl.TrimEnd('/', ' ');
            if (connector is Kavita kavita)
            {
                Kavita.KavitaSeries? series = null;
                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    series = await kavita.FindSeries(titles, timeout.Token);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    Log.Debug($"Couldn't look up {manga.Name} in Kavita: {e.Message}");
                }
                links.Add(series is { LibraryId: > 0 }
                    ? new ReadLinkDto("Kavita", "Open in Kavita", $"{baseUrl}/library/{series.LibraryId}/series/{series.Id}", true)
                    : new ReadLinkDto("Kavita", "Open Kavita", baseUrl, false));
            }
            else
            {
                links.Add(new ReadLinkDto(connector.LibraryType.ToString(), $"Find in {connector.LibraryType}",
                    $"{baseUrl}/search?q={Uri.EscapeDataString(manga.Name)}", false));
            }
        }
        return TypedResults.Ok(links);
    }
}
