using API.Downloads;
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
            // The address for links if one was set (the one Tranga uses may only work inside Docker)
            string baseUrl = (ReadLinkAddresses.Get(connector.Key) ?? connector.BaseUrl).TrimEnd('/', ' ');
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
            else if (connector is Komga komga)
            {
                Komga.KomgaSeries? series = null;
                try
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    series = await komga.FindSeries(titles, timeout.Token);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    Log.Debug($"Couldn't look up {manga.Name} in Komga: {e.Message}");
                }
                links.Add(series is not null
                    ? new ReadLinkDto("Komga", "Open in Komga", $"{baseUrl}/series/{Uri.EscapeDataString(series.Id)}", true)
                    : new ReadLinkDto("Komga", "Find in Komga", $"{baseUrl}/search?q={Uri.EscapeDataString(manga.Name)}", false));
            }
            else
            {
                links.Add(new ReadLinkDto(connector.LibraryType.ToString(), $"Find in {connector.LibraryType}",
                    $"{baseUrl}/search?q={Uri.EscapeDataString(manga.Name)}", false));
            }
        }
        return TypedResults.Ok(links);
    }

    /// <summary>A reading server's address for links</summary>
    /// <param name="LibraryConnectorId">LibraryConnector.Key</param>
    /// <param name="LinkUrl">Address used in links (null: the one Tranga uses)</param>
    public record ReadLinkAddressDto(string LibraryConnectorId, string? LinkUrl);

    /// <summary>Address for links, for an address set by the user</summary>
    /// <param name="LinkUrl">e.g. https://kavita.example.com, or empty to use the address Tranga uses</param>
    public record ReadLinkAddressRequest(string? LinkUrl);

    /// <summary>
    /// The addresses used in links to reading servers, where they differ from the address Tranga uses
    /// </summary>
    /// <response code="200"></response>
    [HttpGet("Addresses")]
    [ProducesResponseType<List<ReadLinkAddressDto>>(Status200OK, "application/json")]
    public Ok<List<ReadLinkAddressDto>> GetAddresses() =>
        TypedResults.Ok(ReadLinkAddresses.All().Select(kv => new ReadLinkAddressDto(kv.Key, kv.Value)).ToList());

    /// <summary>
    /// Sets the address used in links to a reading server (for when the address Tranga uses, e.g. "http://kavita:5000"
    /// inside Docker, doesn't open in a browser). Empty: use the address Tranga uses.
    /// </summary>
    /// <param name="LibraryConnectorId">LibraryConnector.Key</param>
    /// <param name="request"></param>
    /// <response code="200">Saved; the address now used</response>
    /// <response code="400">Not an http(s) address</response>
    /// <response code="404">No such reading server</response>
    [HttpPut("Addresses/{LibraryConnectorId}")]
    [ProducesResponseType<ReadLinkAddressDto>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status400BadRequest, "text/plain")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<ReadLinkAddressDto>, BadRequest<string>, NotFound<string>>> PutAddress(string LibraryConnectorId,
        [FromBody] ReadLinkAddressRequest request)
    {
        if (!await libraryContext.LibraryConnectors.AnyAsync(c => c.Key == LibraryConnectorId, HttpContext.RequestAborted))
            return TypedResults.NotFound(nameof(LibraryConnectorId));
        if (!string.IsNullOrWhiteSpace(request.LinkUrl) && ReadLinkAddresses.Normalize(request.LinkUrl) is null)
            return TypedResults.BadRequest("Enter a full address starting with http:// or https://");
        ReadLinkAddresses.Set(LibraryConnectorId, request.LinkUrl);
        return TypedResults.Ok(new ReadLinkAddressDto(LibraryConnectorId, ReadLinkAddresses.Get(LibraryConnectorId)));
    }
}
