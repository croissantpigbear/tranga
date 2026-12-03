using API.Controllers.DTOs;
using API.Schema.ActionsContext;
using API.Schema.ActionsContext.Actions;
using API.Schema.MangaContext;
using API.Workers;
using API.Workers.MangaDownloadWorkers;
using Asp.Versioning;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Soenneker.Utils.String.NeedlemanWunsch;
using static Microsoft.AspNetCore.Http.StatusCodes;
using AltTitle = API.Controllers.DTOs.AltTitle;
using Author = API.Controllers.DTOs.Author;
using Chapter = API.Schema.MangaContext.Chapter;
using Link = API.Controllers.DTOs.Link;
using Manga = API.Controllers.DTOs.Manga;

// ReSharper disable InconsistentNaming

namespace API.Controllers;

[ApiVersion(2)]
[ApiController]
[Route("v{v:apiVersion}/[controller]")]
public class MangaController(MangaContext context, ActionsContext actionsContext) : ControllerBase
{
    
    /// <summary>
    /// Returns all cached <see cref="DTOs.Manga"/>
    /// </summary>
    /// <response code="200"><see cref="MinimalManga"/> exert of <see cref="Schema.MangaContext.Manga"/>. Use <see cref="GetManga"/> for more information</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpGet]
    [ProducesResponseType<List<MinimalManga>>(Status200OK, "application/json")]
    [ProducesResponseType(Status500InternalServerError)]
    public async Task<Results<Ok<List<MinimalManga>>, InternalServerError>> GetAllManga ()
    {
        if (await context.Mangas.Include(m => m.MangaConnectorIds)
                .OrderBy(m => m.Name)
                .ToArrayAsync(HttpContext.RequestAborted) is not
            { } result)
            return TypedResults.InternalServerError();
        
        return TypedResults.Ok(result.Select(m =>
        {
            IEnumerable<DTOs.MangaConnectorId<Manga>> ids = m.MangaConnectorIds.Select(id => new DTOs.MangaConnectorId<Manga>(id.Key, id.MangaConnectorName, id.ObjId, id.WebsiteUrl, id.UseForDownload));
            return new MinimalManga(m.Key, m.Name, m.Description, m.ReleaseStatus, ids) { LibraryId = m.LibraryId };
        }).ToList());
    }
    
    /// <summary>Facts about a series for the home page's filters</summary>
    /// <param name="Year">Year it started</param>
    /// <param name="OriginalLanguage">Original language (ja, ko, zh, …)</param>
    /// <param name="Chapters">Chapters Tranga knows (in the download language)</param>
    /// <param name="Downloaded">Chapters downloaded</param>
    /// <param name="LastNewChapterUtc">When Tranga last found a new chapter (within the release log's year)</param>
    public record MangaFilterFactsDto(uint? Year, string? OriginalLanguage, int Chapters, int Downloaded, DateTime? LastNewChapterUtc);

    /// <summary>
    /// Year, original language, chapter counts and last new chapter of every series, for filtering the library
    /// </summary>
    /// <response code="200">Manga.Key → facts</response>
    [HttpGet("FilterFacts")]
    [ProducesResponseType<Dictionary<string, MangaFilterFactsDto>>(Status200OK, "application/json")]
    public async Task<Ok<Dictionary<string, MangaFilterFactsDto>>> GetFilterFacts()
    {
        CancellationToken ct = HttpContext.RequestAborted;
        var mangas = await context.Mangas.AsNoTracking()
            .Select(m => new { m.Key, m.Year, m.OriginalLanguage })
            .ToListAsync(ct);
        var counts = await context.Chapters.AsNoTracking()
            .GroupBy(c => c.ParentMangaId)
            .Select(g => new { MangaId = g.Key, Chapters = g.Count(), Downloaded = g.Count(c => c.Downloaded) })
            .ToDictionaryAsync(x => x.MangaId, ct);
        Dictionary<string, DateTime> lastFound = API.Downloads.ReleaseLog.All()
            .GroupBy(e => e.MangaId)
            .ToDictionary(g => g.Key, g => g.Max(e => e.FoundUtc));
        return TypedResults.Ok(mangas.ToDictionary(m => m.Key, m => new MangaFilterFactsDto(m.Year, m.OriginalLanguage,
            counts.TryGetValue(m.Key, out var c) ? c.Chapters : 0, counts.TryGetValue(m.Key, out var d) ? d.Downloaded : 0,
            lastFound.TryGetValue(m.Key, out DateTime f) ? f : null)));
    }

    /// <summary>
    /// Every series' alternative titles (for searching the library by any of its names)
    /// </summary>
    /// <response code="200">Manga.Key → alternative titles (series without any are left out)</response>
    [HttpGet("AltTitles")]
    [ProducesResponseType<Dictionary<string, List<string>>>(Status200OK, "application/json")]
    public async Task<Ok<Dictionary<string, List<string>>>> GetAllAltTitles()
    {
        var rows = await context.Mangas.AsNoTracking()
            .Select(m => new { m.Key, Titles = m.AltTitles.Select(a => a.Title).ToList() })
            .ToListAsync(HttpContext.RequestAborted);
        return TypedResults.Ok(rows.Where(r => r.Titles.Count > 0)
            .ToDictionary(r => r.Key, r => r.Titles.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
    }

    /// <summary>
    /// Returns all <see cref="Schema.MangaContext.Manga"/> that are being downloaded from at least one <see cref="API.MangaConnectors.MangaConnector"/>
    /// </summary>
    /// <response code="200"><see cref="MinimalManga"/> exert of <see cref="Schema.MangaContext.Manga"/>. Use <see cref="GetManga"/> for more information</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpGet("Downloading")]
    [ProducesResponseType<MinimalManga[]>(Status200OK, "application/json")]
    [ProducesResponseType(Status500InternalServerError)]
    public async Task<Results<Ok<List<MinimalManga>>, InternalServerError>> GetMangaDownloading()
    {
        if (await context.Mangas
                .Include(m => m.MangaConnectorIds)
                .Where(m => m.MangaConnectorIds.Any(id => id.UseForDownload))
                .OrderBy(m => m.Name)
                .ToArrayAsync(HttpContext.RequestAborted) is not { } result)
            return TypedResults.InternalServerError();

        return TypedResults.Ok(result.Select(m =>
        {
            IEnumerable<DTOs.MangaConnectorId<Manga>> ids = m.MangaConnectorIds.Select(id => new DTOs.MangaConnectorId<Manga>(id.Key, id.MangaConnectorName, id.ObjId, id.WebsiteUrl, id.UseForDownload));
            return new MinimalManga(m.Key, m.Name, m.Description, m.ReleaseStatus, ids) { LibraryId = m.LibraryId };
        }).ToList());
    }

    /// <summary>
    /// Return <see cref="Schema.MangaContext.Manga"/> with <paramref name="MangaId"/>
    /// </summary>
    /// <param name="MangaId"><see cref="Schema.MangaContext.Manga"/>.Key</param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="Manga"/> with <paramref name="MangaId"/> not found</response>
    [HttpGet("{MangaId}")]
    [ProducesResponseType<Manga>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<Manga>, NotFound<string>>> GetManga (string MangaId)
    {
        if (await context.MangaWithMetadata().Include(m => m.MangaConnectorIds).FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        
        IEnumerable<DTOs.MangaConnectorId<Manga>> ids = manga.MangaConnectorIds.Select(id => new DTOs.MangaConnectorId<Manga>(id.Key, id.MangaConnectorName, id.ObjId, id.WebsiteUrl, id.UseForDownload));
        IEnumerable<Author> authors = manga.Authors.Select(a => new Author(a.Key, a.AuthorName));
        IEnumerable<string> tags = manga.MangaTags.Select(t => t.Tag);
        IEnumerable<Link> links = manga.Links.Select(l => new Link(l.Key, l.LinkProvider, l.LinkUrl));
        IEnumerable<AltTitle> altTitles = manga.AltTitles.Select(a => new AltTitle(a.Language, a.Title));
        Manga result = new (manga.Key, manga.Name, manga.Description, manga.ReleaseStatus, ids, manga.IgnoreChaptersBefore, manga.Year, manga.OriginalLanguage, authors, tags, links, altTitles, manga.LibraryId);
        
        return TypedResults.Ok(result);
    }

    /// <summary>
    /// Delete <see cref="Manga"/> with <paramref name="MangaId"/>
    /// </summary>
    /// <param name="MangaId"><see cref="Manga"/>.Key</param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="Manga"/> with <paramref name="MangaId"/> not found</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpDelete("{MangaId}")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType<string>(Status500InternalServerError, "text/plain")]
    public async Task<Results<Ok, NotFound<string>, InternalServerError<string>>> DeleteManga (string MangaId)
    {
        if(await context.Mangas.FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        context.Remove(manga);
        
        if(await context.Sync(HttpContext.RequestAborted, GetType(), System.Reflection.MethodBase.GetCurrentMethod()?.Name) is { success: false } result)
            return TypedResults.InternalServerError(result.exceptionMessage);
        return TypedResults.Ok();
    }


    /// <summary>
    /// Merge two <see cref="Manga"/> into one. THIS IS NOT REVERSIBLE! The kept series gets the other's websites, names
    /// (as alternative titles), links and missing details; the other's downloaded chapters are moved into its folder.
    /// </summary>
    /// <param name="MangaIdFrom"><see cref="Manga"/>.Key of <see cref="Manga"/> merging data from (getting deleted)</param>
    /// <param name="MangaIdInto"><see cref="Manga"/>.Key of <see cref="Manga"/> merging data into</param>
    /// <response code="200">What was merged</response>
    /// <response code="400">Both are the same series, or saving failed</response>
    /// <response code="404"><see cref="Manga"/> with <paramref name="MangaIdFrom"/> or <paramref name="MangaIdInto"/> not found</response>
    [HttpPost("{MangaIdFrom}/MergeInto/{MangaIdInto}")]
    [ProducesResponseType<string>(Status200OK, "text/plain")]
    [ProducesResponseType<string>(Status400BadRequest, "text/plain")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<string>, BadRequest<string>, NotFound<string>>> MergeIntoManga (string MangaIdFrom, string MangaIdInto)
    {
        if (MangaIdFrom != MangaIdInto && !await context.Mangas.AnyAsync(m => m.Key == MangaIdFrom, HttpContext.RequestAborted))
            return TypedResults.NotFound(nameof(MangaIdFrom));
        if (MangaIdFrom != MangaIdInto && !await context.Mangas.AnyAsync(m => m.Key == MangaIdInto, HttpContext.RequestAborted))
            return TypedResults.NotFound(nameof(MangaIdInto));
        API.Library.MangaMerger.Result result = await API.Library.MangaMerger.Merge(context, MangaIdFrom, MangaIdInto, HttpContext.RequestAborted);
        return result.Ok ? TypedResults.Ok(result.Message) : TypedResults.BadRequest(result.Message);
    }

    /// <summary>
    /// Returns Cover of <see cref="Manga"/> with <paramref name="MangaId"/>
    /// </summary>
    /// <param name="MangaId"><see cref="Manga"/>.Key</param>
    /// <param name="CoverSize">Size of the cover returned
    /// <br /> - <see cref="CoverSize.Small"/> <see cref="Constants.ImageSmSize"/>
    /// <br /> - <see cref="CoverSize.Medium"/> <see cref="Constants.ImageMdSize"/>
    /// <br /> - <see cref="CoverSize.Large"/> <see cref="Constants.ImageLgSize"/>
    /// </param>
    /// <response code="200">JPEG Image</response>
    /// <response code="204">Cover not loaded</response>
    /// <response code="404"><see cref="Manga"/> with <paramref name="MangaId"/> not found</response>
    /// <response code="503">Retry later, downloading cover</response>
    [HttpGet("{MangaId}/Cover/{CoverSize?}")]
    [ProducesResponseType<FileContentResult>(Status200OK,"image/jpeg")]
    [ProducesResponseType(Status204NoContent)]
    [ProducesResponseType(Status400BadRequest)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType(Status503ServiceUnavailable)]
    public async Task<Results<FileContentHttpResult, NoContent, BadRequest, NotFound<string>, StatusCodeHttpResult>> GetCover (string MangaId, CoverSize? CoverSize = null)
    {
        if (await context.Mangas.FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));

        string cache = CoverSize switch
        {
            MangaController.CoverSize.Small => TrangaSettings.CoverImageCacheSmall,
            MangaController.CoverSize.Medium => TrangaSettings.CoverImageCacheMedium,
            MangaController.CoverSize.Large => TrangaSettings.CoverImageCacheLarge,
            _ => TrangaSettings.CoverImageCacheOriginal
        };

        if (await manga.GetCoverImage(cache, HttpContext.RequestAborted) is not { } data)
        {
            return TypedResults.NotFound("Image not in cache");
        }
        
        DateTime lastModified = data.fileInfo.LastWriteTime;
        EntityTagHeaderValue entityTagHeaderValue = EntityTagHeaderValue.Parse($"\"{lastModified.Ticks}\"");
        // Browsers keep covers for an hour without asking, then ask "changed?" (If-None-Match) and get a 304 if not.
        // (This checked the ETag header, which browsers don't send, so every cover was downloaded again every time.)
        HttpContext.Response.Headers.CacheControl = "public, max-age=3600";
        HttpContext.Response.Headers.ETag = entityTagHeaderValue.Tag.Value;
        if (HttpContext.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(t => t.Trim() == entityTagHeaderValue.Tag.Value || t.Trim() == "*")))
            return TypedResults.StatusCode(Status304NotModified);
        return TypedResults.Bytes(data.stream.ToArray(), "image/jpeg", lastModified: new DateTimeOffset(lastModified), entityTag: entityTagHeaderValue);
    }
    public enum CoverSize { Original, Large, Medium, Small }

    /// <summary>
    /// Move <see cref="Manga"/> to different <see cref="DTOs.FileLibrary"/>
    /// </summary>
    /// <param name="MangaId"><see cref="Manga"/>.Key</param>
    /// <param name="LibraryId"><see cref="DTOs.FileLibrary"/>.Key</param>
    /// <response code="202">Folder is going to be moved</response>
    /// <response code="404"><paramref name="MangaId"/> or <paramref name="LibraryId"/> not found</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpPost("{MangaId}/ChangeLibrary/{LibraryId}")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType<string>(Status500InternalServerError,  "text/plain")]
    public async Task<Results<Ok, NotFound<string>, InternalServerError<string>>> ChangeLibrary(string MangaId, string LibraryId)
    {
        if (await context.Mangas
                .Include(m => m.Library)
                .Include(m => m.Chapters)
                .FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        if (await context.FileLibraries.FirstOrDefaultAsync(l => l.Key == LibraryId, HttpContext.RequestAborted) is not { } library)
            return TypedResults.NotFound(nameof(LibraryId));
        
        if(manga.LibraryId == library.Key)
            return TypedResults.Ok();

        // Move the whole series folder (chapters, cover and anything else in it) when the new library doesn't have one
        // yet; otherwise move the downloaded chapters into the folder that's there
        string? oldFolder = manga.Library is { } oldLibrary ? Path.Join(oldLibrary.BasePath, manga.DirectoryName) : null;
        string newFolder = Path.Join(library.BasePath, manga.DirectoryName);
        List<MoveFileOrFolderWorker> workers;
        if (oldFolder is not null && Directory.Exists(oldFolder) && !Directory.Exists(newFolder))
        {
            manga.Library = library;
            workers = [new MoveFileOrFolderWorker(newFolder, oldFolder)];
        }
        else
        {
            Dictionary<Chapter, string?> oldPaths = manga.Chapters.Where(ch => ch.Downloaded).ToDictionary(ch => ch, ch => ch.FullArchiveFilePath);
            manga.Library = library;
            workers = oldPaths.Where(kv => kv.Value is not null)
                .Select(kv => new MoveFileOrFolderWorker(kv.Key.FullArchiveFilePath!, kv.Value!)).ToList();
        }
        Tranga.AddWorkers(workers);
        
        if(await context.Sync(HttpContext.RequestAborted, GetType(), "Move Manga") is { success: false } mangaContextResult)
            return TypedResults.InternalServerError(mangaContextResult.exceptionMessage);
        
        actionsContext.Actions.Add(new LibraryMovedActionRecord(manga, library));
        if(await actionsContext.Sync(HttpContext.RequestAborted, GetType(), "Move Manga") is { success: false } actionsContextResult)
            return TypedResults.InternalServerError(actionsContextResult.exceptionMessage);
        
        return TypedResults.Ok();
    }

    /// <summary>
    /// (Un-)Marks <see cref="Manga"/> as requested for Download from <see cref="API.MangaConnectors.MangaConnector"/>
    /// </summary>
    /// <param name="MangaId"><see cref="Manga"/> with <paramref name="MangaId"/></param>
    /// <param name="MangaConnectorName"><see cref="API.MangaConnectors.MangaConnector"/> with <paramref name="MangaConnectorName"/></param>
    /// <param name="IsRequested">true to mark as requested, false to mark as not-requested</param>
    /// <response code="200"></response>
    /// <response code="404"><paramref name="MangaId"/> or <paramref name="MangaConnectorName"/> not found</response>
    /// <response code="412"><see cref="Manga"/> was not linked to <see cref="API.MangaConnectors.MangaConnector"/>, so nothing changed</response>
    /// <response code="428"><see cref="Manga"/> is not linked to <see cref="API.MangaConnectors.MangaConnector"/> yet. Search for <see cref="Manga"/> on <see cref="API.MangaConnectors.MangaConnector"/> first (to create a <see cref="DTOs.MangaConnectorId{T}"/>).</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpPatch("{MangaId}/DownloadFrom/{MangaConnectorName}/{IsRequested}")]
    [ProducesResponseType(Status200OK)]
    [ProducesResponseType<string>(Status404NotFound,  "text/plain")]
    [ProducesResponseType<string>(Status412PreconditionFailed,  "text/plain")]
    [ProducesResponseType<string>(Status428PreconditionRequired,  "text/plain")]
    [ProducesResponseType<string>(Status500InternalServerError,  "text/plain")]
    public async Task<Results<Ok, NotFound<string>, StatusCodeHttpResult, InternalServerError<string>>> MarkAsRequested(string MangaId, string MangaConnectorName, bool IsRequested)
    {
        if (await context.Mangas
                .Include(m => m.Chapters)
                .ThenInclude(c => c.MangaConnectorIds.Where(chID => chID.MangaConnectorName == MangaConnectorName))
                .Include(m => m.MangaConnectorIds.Where(mId => mId.MangaConnectorName == MangaConnectorName))
                .FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        if(!Tranga.TryGetMangaConnector(MangaConnectorName, out API.MangaConnectors.MangaConnector? _))
            return TypedResults.NotFound(nameof(MangaConnectorName));

        if (manga.MangaConnectorIds.FirstOrDefault(mId => mId.MangaConnectorName == MangaConnectorName) is not { } mcId)
        {
            if(IsRequested)
                return TypedResults.StatusCode(Status428PreconditionRequired);
            else
                return TypedResults.StatusCode(Status412PreconditionFailed);
        }
        else
        {
            mcId.UseForDownload = IsRequested;
        }

        if (manga.Chapters.SelectMany(ch =>
                ch.MangaConnectorIds.Where(chID => chID.MangaConnectorName == MangaConnectorName)) is { } chIds)
        {
            foreach (Schema.MangaContext.MangaConnectorId<Chapter> chId in chIds)
            {
                // Switching a website on doesn't select chapters before the series' "start from chapter"
                if (IsRequested && Chapter.IsBeforeStart(chId.Obj.ChapterNumber, manga.IgnoreChaptersBefore))
                    continue;
                chId.UseForDownload = IsRequested;
            }
        }

        if(await context.Sync(HttpContext.RequestAborted, GetType(), "Update download from MangaConnector.") is { success: false } result)
            return TypedResults.InternalServerError(result.exceptionMessage);

        DownloadCoverFromMangaconnectorWorker downloadCover = new(mcId);
        RetrieveMangaChaptersFromMangaconnectorWorker retrieveChapters = new(mcId, Tranga.Settings.DownloadLanguage);
        Tranga.AddWorkers([downloadCover, retrieveChapters]);

        // Store extra details (MangaUpdates, MangaDex content rating) once, when a Manga joins the library
        if (IsRequested && !Tranga.GetKnownWorkers().OfType<FetchExtraMetadataWorker>().Any(w => w.MangaId == manga.Key))
            Tranga.AddWorker(new FetchExtraMetadataWorker(manga.Key));
        
        return TypedResults.Ok();
    }

    /// <summary>
    /// Check the <see cref="API.MangaConnectors.MangaConnector"/>s a <see cref="Manga"/> is downloaded from for new <see cref="Chapter"/>s now,
    /// instead of waiting for the next periodic check, and refresh its cover.
    /// Which <see cref="Chapter"/>s are marked for download is not changed; newly found <see cref="Chapter"/>s are marked like in the periodic check.
    /// </summary>
    /// <param name="MangaId"><see cref="Manga"/>.Key</param>
    /// <response code="202">Number of <see cref="API.MangaConnectors.MangaConnector"/>s a check was queued for (checks already queued or running are not added again)</response>
    /// <response code="404"><see cref="Manga"/> with <paramref name="MangaId"/> not found</response>
    /// <response code="412"><see cref="Manga"/> is not marked for download from any <see cref="API.MangaConnectors.MangaConnector"/></response>
    [HttpPost("{MangaId}/Refresh")]
    [ProducesResponseType<int>(Status202Accepted, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType(Status412PreconditionFailed)]
    public async Task<Results<Accepted<int>, NotFound<string>, StatusCodeHttpResult>> RefreshManga(string MangaId)
    {
        if (await context.Mangas
                .Include(m => m.MangaConnectorIds)
                .FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));

        List<Schema.MangaContext.MangaConnectorId<Schema.MangaContext.Manga>> downloadFrom =
            manga.MangaConnectorIds.Where(id => id.UseForDownload).ToList();
        if (downloadFrom.Count == 0)
            return TypedResults.StatusCode(Status412PreconditionFailed);

        HashSet<string> alreadyQueued = Tranga.GetKnownWorkers()
            .OfType<RetrieveMangaChaptersFromMangaconnectorWorker>()
            .Select(w => w.MangaConnectorIdId)
            .ToHashSet();

        List<BaseWorker> workers = [];
        foreach (Schema.MangaContext.MangaConnectorId<Schema.MangaContext.Manga> mcId in downloadFrom.Where(id => !alreadyQueued.Contains(id.Key)))
        {
            workers.Add(new DownloadCoverFromMangaconnectorWorker(mcId));
            workers.Add(new RetrieveMangaChaptersFromMangaconnectorWorker(mcId, Tranga.Settings.DownloadLanguage));
        }
        Tranga.AddWorkers(workers);

        return TypedResults.Accepted((string?)null, workers.Count / 2);
    }
    
    /// <summary>
    /// Initiate a search for <see cref="API.Schema.MangaContext.Manga"/> on a different <see cref="API.MangaConnectors.MangaConnector"/>
    /// </summary>
    /// <param name="MangaId"><see cref="API.Schema.MangaContext.Manga"/> with <paramref name="MangaId"/></param>
    /// <param name="MangaConnectorName"><see cref="API.MangaConnectors.MangaConnector"/>.Name</param>
    /// <response code="200"><see cref="MinimalManga"/> exert of <see cref="Schema.MangaContext.Manga"/></response>
    /// <response code="404"><see cref="API.MangaConnectors.MangaConnector"/> with Name not found</response>
    /// <response code="412"><see cref="API.MangaConnectors.MangaConnector"/> with Name is disabled</response>
    [HttpGet("{MangaId}/OnMangaConnector/{MangaConnectorName}")]
    [ProducesResponseType<List<MinimalManga>>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType(Status406NotAcceptable)]
    public async Task<Results<Ok<List<MinimalManga>>, NotFound<string>, StatusCodeHttpResult>> SearchOnDifferentConnector (string MangaId, string MangaConnectorName)
    {
        if (await context.Mangas.FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));

        return new SearchController(context).SearchManga(MangaConnectorName, manga.Name);
    }
    
    /// <summary>
    /// Returns all <see cref="Manga"/> which where Authored by <see cref="Author"/> with <paramref name="AuthorId"/>
    /// </summary>
    /// <param name="AuthorId"><see cref="Author"/>.Key</param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="Author"/> with <paramref name="AuthorId"/></response>
    /// /// <response code="500">Error during Database Operation</response>
    [HttpGet("WithAuthorId/{AuthorId}")]
    [ProducesResponseType<List<Manga>>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<List<Manga>>, NotFound<string>, InternalServerError>> GetMangaWithAuthorIds (string AuthorId)
    {
        if (await context.Authors.FirstOrDefaultAsync(a => a.Key == AuthorId, HttpContext.RequestAborted) is not { } _)
            return TypedResults.NotFound(nameof(AuthorId));

        if (await context.MangaWithMetadata().Include(m => m.MangaConnectorIds)
                .Where(m => m.Authors.Any(a => a.Key == AuthorId))
                .OrderBy(m => m.Name)
                .ToListAsync(HttpContext.RequestAborted) is not { } result)
            return TypedResults.InternalServerError();

        return TypedResults.Ok(result.Select(m =>
        {
            IEnumerable<DTOs.MangaConnectorId<Manga>> ids = m.MangaConnectorIds.Select(id => new DTOs.MangaConnectorId<Manga>(id.Key, id.MangaConnectorName, id.ObjId, id.WebsiteUrl, id.UseForDownload));
            IEnumerable<Author> authors = m.Authors.Select(a => new Author(a.Key, a.AuthorName));
            IEnumerable<string> tags = m.MangaTags.Select(t => t.Tag);
            IEnumerable<Link> links = m.Links.Select(l => new Link(l.Key, l.LinkProvider, l.LinkUrl));
            IEnumerable<AltTitle> altTitles = m.AltTitles.Select(a => new AltTitle(a.Language, a.Title));
            return new Manga(m.Key, m.Name, m.Description, m.ReleaseStatus, ids, m.IgnoreChaptersBefore, m.Year, m.OriginalLanguage, authors, tags, links, altTitles, m.LibraryId);
        }).ToList());
    }
    
    /// <summary>
    /// Returns all <see cref="Manga"/> with <see cref="Tag"/>
    /// </summary>
    /// <param name="Tag"><see cref="Tag"/>.Tag</param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="Tag"/> not found</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpGet("WithTag/{Tag}")]
    [ProducesResponseType<Manga[]>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType(Status500InternalServerError)]
    public async Task<Results<Ok<List<MinimalManga>>, NotFound<string>, InternalServerError>> GetMangasWithTag (string Tag)
    {
        if (await context.Mangas
                .Include(m => m.MangaConnectorIds)
                .Include(m => m.MangaTags)
                .Where(m => m.MangaTags.Any(t => t.Tag == Tag))
                .OrderBy(m => m.Name)
                .ToListAsync(HttpContext.RequestAborted) is not { } result)
            return TypedResults.InternalServerError();
        
        return TypedResults.Ok(result.Select(m =>
        {
            IEnumerable<DTOs.MangaConnectorId<Manga>> ids = m.MangaConnectorIds.Select(id => new DTOs.MangaConnectorId<Manga>(id.Key, id.MangaConnectorName, id.ObjId, id.WebsiteUrl, id.UseForDownload));
            return new MinimalManga(m.Key, m.Name, m.Description, m.ReleaseStatus, ids) { LibraryId = m.LibraryId };
        }).ToList());
    }

    /// <summary>
    /// Returns <see cref="Schema.MangaContext.Manga"/> with names similar to <see cref="Schema.MangaContext.Manga"/> (identified by <paramref name="MangaId"/>)
    /// </summary>
    /// <param name="MangaId">Key of <see cref="Schema.MangaContext.Manga"/></param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="Schema.MangaContext.Manga"/> with <paramref name="MangaId"/> not found</response>
    /// <response code="500">Error during Database Operation</response>
    [HttpGet("WithSimilarName/{MangaId}")]
    [ProducesResponseType<List<string>>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    [ProducesResponseType(Status500InternalServerError)]
    public async Task<Results<Ok<List<string>>, NotFound<string>, InternalServerError>> GetSimilarManga (string MangaId)
    {
        if (await context.Mangas.FirstOrDefaultAsync(m => m.Key == MangaId, HttpContext.RequestAborted) is not { } manga)
            return TypedResults.NotFound(nameof(MangaId));
        
        string name = manga.Name;

        if (await context.Mangas.Where(m => m.Key != MangaId)
                .ToDictionaryAsync(m => m.Key, m => m.Name, HttpContext.RequestAborted) is not { } mangaNames)
            return TypedResults.InternalServerError();

        List<string> similarIds = mangaNames
            .Where(kv => NeedlemanWunschStringUtil.CalculateSimilarityPercentage(name, kv.Value) > 0.8)
            .Select(kv => kv.Key)
            .ToList();
        
        return TypedResults.Ok(similarIds);
    }

    /// <summary>
    /// Returns the <see cref="DTOs.MangaConnectorId{T}"/> with <see cref="DTOs.MangaConnectorId{T}"/>.Key
    /// </summary>
    /// <param name="MangaConnectorIdId">Key of <see cref="DTOs.MangaConnectorId{T}"/></param>
    /// <response code="200"></response>
    /// <response code="404"><see cref="DTOs.MangaConnectorId{T}"/> with <paramref name="MangaConnectorIdId"/> not found</response>
    [HttpGet("ConnectorId/{MangaConnectorIdId}")]
    [ProducesResponseType<DTOs.MangaConnectorId<Manga>>(Status200OK, "application/json")]
    [ProducesResponseType<string>(Status404NotFound, "text/plain")]
    public async Task<Results<Ok<DTOs.MangaConnectorId<Manga>>, NotFound<string>>> GetMangaMangaConnectorId (string MangaConnectorIdId)
    {
        if (await context.MangaConnectorToManga.FirstOrDefaultAsync(c => c.Key == MangaConnectorIdId, HttpContext.RequestAborted) is not { } mcIdManga)
            return TypedResults.NotFound(nameof(MangaConnectorIdId));

        DTOs.MangaConnectorId<Manga> result = new (mcIdManga.Key, mcIdManga.MangaConnectorName, mcIdManga.ObjId, mcIdManga.WebsiteUrl, mcIdManga.UseForDownload);
        
        return TypedResults.Ok(result);
    }

    /// <summary>
    /// Force re-check failed/undownloaded <see cref="Chapter"/> for <see cref="Manga"/>
    /// </summary>
    /// <param name="mangaId">(optional)<see cref="Manga"/>.Key</param>
    /// <response code="200">Affected Records</response>
    [HttpPost("ForceRecheck")]
    [HttpPost("ForceRecheck/{mangaId?}")]
    [ProducesResponseType<int>(Status200OK, "text/plain")]
    public async Task<Ok<int>> ForceRecheckMangaChapters(string? mangaId = null)
    {
        IQueryable<Schema.MangaContext.MangaConnectorId<Chapter>> queryable = context.MangaConnectorToChapter.Where(chId  => chId.Obj!.Downloaded);
        if(mangaId is not null)
            queryable = queryable.Where(chId => chId.Obj!.ParentMangaId == mangaId);
        
        int rowsAffected = await queryable.ExecuteDeleteAsync(HttpContext.RequestAborted);

        return TypedResults.Ok(rowsAffected);
    }

    /// <summary>
    /// Force re-check a specific <see cref="Chapter"/> by deleting its record.
    /// </summary>
    /// <param name="chapterId"><see cref="Chapter"/>.Key</param>
    /// <response code="200">Affected records</response>
    [HttpPost("ForceRecheck/Chapter/{chapterId}")]
    [ProducesResponseType<int>(Status200OK, "text/plain")]
    public async Task<Ok<int>> ForceRecheckChapter(string chapterId)
    {
        IQueryable<Schema.MangaContext.MangaConnectorId<Chapter>> queryable = context.MangaConnectorToChapter.Where(chId  => chId.ObjId == chapterId);
        
        int rowsAffected = await queryable.ExecuteDeleteAsync(HttpContext.RequestAborted);

        return TypedResults.Ok(rowsAffected);
    }
}