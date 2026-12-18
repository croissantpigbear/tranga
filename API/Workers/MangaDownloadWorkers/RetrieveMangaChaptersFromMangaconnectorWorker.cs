using System.Diagnostics.CodeAnalysis;
using API.MangaConnectors;
using API.Schema.ActionsContext;
using API.Schema.ActionsContext.Actions;
using API.Schema.MangaContext;
using API.Schema.NotificationsContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers.MangaDownloadWorkers;

/// <summary>
/// Retrieves the metadata of available chapters on the Mangaconnector
/// </summary>
/// <param name="mcId"></param>
/// <param name="language"></param>
/// <param name="dependsOn"></param>
public class RetrieveMangaChaptersFromMangaconnectorWorker(MangaConnectorId<Manga> mcId, string language, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn)
{
    private readonly string _mangaConnectorIdId = mcId.Key;

    /// <summary>
    /// Key of the <see cref="MangaConnectorId{T}"/> this worker retrieves Chapters for
    /// </summary>
    public string MangaConnectorIdId => _mangaConnectorIdId;

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ActionsContext ActionsContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private NotificationsContext NotificationsContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        ActionsContext = GetContext<ActionsContext>(serviceScope);
        NotificationsContext = GetContext<NotificationsContext>(serviceScope);
    }
    
    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        Log.DebugFormat("Getting Chapters for MangaConnectorId {0}...", _mangaConnectorIdId);
        // Getting MangaConnector info
        if (await MangaContext.MangaConnectorToManga
                .Include(id => id.Obj)
                .ThenInclude(m => m.Chapters)
                .ThenInclude(ch => ch.MangaConnectorIds)
                .FirstOrDefaultAsync(c => c.Key == _mangaConnectorIdId, CancellationToken) is not { } mangaConnectorId)
        {
            Log.Error("Could not get MangaConnectorId.");
            return []; //TODO Exception?
        }
        if (!Tranga.TryGetMangaConnector(mangaConnectorId.MangaConnectorName, out MangaConnector? mangaConnector))
        {
            Log.Error("Could not get MangaConnector.");
            return []; //TODO Exception?
        }
        Log.DebugFormat("Getting Chapters for MangaConnectorId {0}...", mangaConnectorId);
        
        Manga manga = mangaConnectorId.Obj;
        
        // Retrieve available Chapters from Connector
        (Chapter chapter, MangaConnectorId<Chapter> chapterId)[] listed = mangaConnector.GetChapters(mangaConnectorId, language);
        (Chapter chapter, MangaConnectorId<Chapter> chapterId)[] allChapters = listed.DistinctBy(c => c.Item1.Key).ToArray();
        Log.DebugFormat("Got {0} chapters from connector.", allChapters.Length);

        // MangaDex removes fan translations once a series is licensed: notice chapters that vanished from its list
        Notification? removedNotice = null;
        if (mangaConnector is MangaDex mangaDex && mangaConnectorId.UseForDownload
            && mangaDex.LastChapterListComplete(mangaConnectorId.IdOnConnectorSite))
        {
            List<MangaConnectorId<Chapter>> known = manga.Chapters
                .SelectMany(c => c.MangaConnectorIds)
                .Where(id => id.MangaConnectorName == mangaConnector.Name)
                .ToList();
            List<MangaConnectorId<Chapter>> removed = API.Downloads.LicenseWatch.Missing(known, id => id.IdOnConnectorSite,
                listed.Select(c => c.chapterId.IdOnConnectorSite));
            if (removed.Count > 0)
            {
                List<MangaConnectorId<Chapter>> notDownloaded = removed.Where(r => !r.Obj.Downloaded).ToList();
                // They can't be downloaded from MangaDex any more; another website (if linked) takes over
                foreach (MangaConnectorId<Chapter> r in notDownloaded)
                    r.UseForDownload = false;
                Log.Info($"{manga.Name}: {removed.Count} chapters are no longer on MangaDex ({notDownloaded.Count} not downloaded).");
                if (API.Downloads.LicenseWatch.MarkRemoved(manga.Key, removed.Count, notDownloaded.Count))
                    removedNotice = new Notification(
                        Shorten($"Removed from MangaDex: {manga.Name}", 128),
                        Shorten($"{removed.Count} {(removed.Count == 1 ? "chapter is" : "chapters are")} no longer on MangaDex" +
                                (notDownloaded.Count > 0 ? $" ({notDownloaded.Count} not downloaded yet)" : "") +
                                ". This usually means an official English release; fan translations may stop. " +
                                "Add the series from another website in Tranga to keep it going.", 512),
                        NotificationUrgency.High);
            }
        }
        
        // A chapter link's key comes from the website and the chapter's id there, so it's unique across all series.
        // Skip links that already belong to a different chapter (the website renumbered a chapter, the same series
        // is in Tranga twice, or a website reuses chapter ids); adding them again fails the whole save.
        allChapters = allChapters.DistinctBy(c => c.chapterId.Key).ToArray();
        string[] linkKeys = allChapters.Select(c => c.chapterId.Key).ToArray();
        Dictionary<string, string> linkedTo = await MangaContext.MangaConnectorToChapter.AsNoTracking()
            .Where(l => linkKeys.Contains(l.Key))
            .Select(l => new { l.Key, l.ObjId })
            .ToDictionaryAsync(l => l.Key, l => l.ObjId, CancellationToken);
        (Chapter chapter, MangaConnectorId<Chapter> chapterId)[] taken = allChapters
            .Where(c => linkedTo.TryGetValue(c.chapterId.Key, out string? objId) && objId != c.chapter.Key).ToArray();
        if (taken.Length > 0)
        {
            Log.Warn($"{manga.Name}: skipped {taken.Length} chapter(s) from {mangaConnector.Name} whose link already belongs to another chapter " +
                     $"(e.g. Ch.{taken[0].chapter.ChapterNumber}, id {taken[0].chapterId.IdOnConnectorSite}).");
            allChapters = allChapters.Except(taken).ToArray();
        }

        // Filter for new Chapters
        List<(Chapter chapter, MangaConnectorId<Chapter> chapterId)> newChapters = allChapters.Where<(Chapter chapter, MangaConnectorId<Chapter> chapterId)>(ch =>
            manga.Chapters.All(c => c.Key != ch.chapter.Key)).ToList();
        Log.DebugFormat("Got {0} new chapters.", newChapters.Count);

        // New chapters of a series Tranga already had are releases (for the release calendar)
        if (mangaConnectorId.UseForDownload && manga.Chapters.Count > 0)
            API.Downloads.ReleaseLog.Record(manga.Key, newChapters.Select(ch => ch.chapter.Key).ToList());

        // Add Chapters to Manga
        manga.Chapters = manga.Chapters.Union(newChapters.Select(ch => ch.chapter)).ToList();
        
        // Filter for new ChapterIds
        List<MangaConnectorId<Chapter>> existingChapterIds = manga.Chapters.SelectMany(c => c.MangaConnectorIds).ToList();
        List<MangaConnectorId<Chapter>> newIds = allChapters.Select(ch => ch.chapterId)
            .Where(newCh => !existingChapterIds.Any(existing =>
                existing.MangaConnectorName == newCh.MangaConnectorName &&
                existing.IdOnConnectorSite == newCh.IdOnConnectorSite))
            .ToList();
        // Match tracked entities of Chapters
        foreach (MangaConnectorId<Chapter> newId in newIds)
            newId.Obj = manga.Chapters.First(ch => ch.Key == newId.ObjId);
        Log.DebugFormat("Got {0} new download-Ids.", newIds.Count);
        
        // Add new ChapterIds to Database
        MangaContext.MangaConnectorToChapter.AddRange(newIds);

        // If Manga is marked for Download from Connector, mark its new chapter links as UseForDownload: new Chapters, and
        // Chapters already known from another website that weren't downloaded yet (e.g. after moving to another website)
        if (mangaConnectorId.UseForDownload)
        {
            // Chapters new to this Manga (their links are already attached to them, so they aren't in newIds)
            // Chapters before the series' "start from chapter" are left alone
            foreach ((Chapter chapter, MangaConnectorId<Chapter> chapterId) in newChapters)
                if (!Chapter.IsBeforeStart(chapter.ChapterNumber, manga.IgnoreChaptersBefore))
                    chapterId.UseForDownload = true;
            // New links for Chapters already known from another website
            foreach (MangaConnectorId<Chapter> chapterId in newIds)
            {
                if (!chapterId.Obj.Downloaded && !Chapter.IsBeforeStart(chapterId.Obj.ChapterNumber, manga.IgnoreChaptersBefore))
                    chapterId.UseForDownload = true;
            }
        }

        // An imported folder: chapters whose files are already there count as downloaded
        if (API.Imports.LibraryImport.IsPending(manga.Key))
        {
            await MangaContext.Entry(manga).Reference(m => m.Library).LoadAsync(CancellationToken);
            API.Imports.LibraryImport.MatchExisting(manga, manga.Chapters);
        }

        if(await MangaContext.Sync(CancellationToken, GetType(), "Chapters retrieved") is { success: false } mangaContextException)
            Log.ErrorFormat("Failed to save database changes: {0}", mangaContextException.exceptionMessage);

        if (removedNotice is not null)
        {
            await NotificationsContext.Notifications.AddAsync(removedNotice, CancellationToken);
            if (await NotificationsContext.Sync(CancellationToken, GetType(), "Chapters removed from MangaDex") is { success: false } ne)
                Log.Error($"Failed to save notification: {ne.exceptionMessage}");
        }

        ActionsContext.Actions.Add(new ChaptersRetrievedActionRecord(manga));
        if(await ActionsContext.Sync(CancellationToken, GetType(), "Chapters retrieved") is { success: false } actionsContextException)
            Log.ErrorFormat("Failed to save database changes: {0}", actionsContextException.exceptionMessage);

        return [];
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public override string ToString() => $"{base.ToString()} {_mangaConnectorIdId}";
}