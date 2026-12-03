using API.Schema.MangaContext;
using API.Workers;
using API.Workers.MangaDownloadWorkers;
using log4net;
using Microsoft.EntityFrameworkCore;

namespace API.Library;

/// <summary>
/// Merges one series into another (for duplicates): the kept series gets the other's websites, its name and alternative
/// titles (as alternative titles), links, and missing details, and the other's downloaded chapter files are moved into
/// the kept series' folder. The other series is then removed. Downloaded files are never deleted: a chapter both series
/// have stays where it is in the old folder.
/// </summary>
public static class MangaMerger
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(MangaMerger));

    public record Result(bool Ok, string Message, int WebsitesAdded = 0, int ChaptersMoved = 0, int ChaptersLeft = 0);

    public static async Task<Result> Merge(MangaContext context, string fromId, string intoId, CancellationToken ct)
    {
        if (fromId == intoId)
            return new Result(false, "A series can't be merged into itself.");
        if (await context.MangaIncludeAll().FirstOrDefaultAsync(m => m.Key == fromId, ct) is not { } from)
            return new Result(false, "The series to merge from doesn't exist.");
        if (await context.MangaIncludeAll().FirstOrDefaultAsync(m => m.Key == intoId, ct) is not { } into)
            return new Result(false, "The series to merge into doesn't exist.");

        // What to take over, worked out before the other series is removed
        var websites = from.MangaConnectorIds
            .Where(id => into.MangaConnectorIds.All(x => x.MangaConnectorName != id.MangaConnectorName))
            .Select(id => (id.MangaConnectorName, id.IdOnConnectorSite, id.WebsiteUrl, id.UseForDownload))
            .ToList();
        var files = from.Chapters
            .Select(c => (c.ChapterNumber, c.VolumeNumber, c.Title, Path: SafePath(c)))
            .Where(c => c.Path is not null && File.Exists(c.Path))
            .ToList();
        List<string> titles = from.AltTitles.Select(a => a.Title).Prepend(from.Name).ToList();
        List<(string Provider, string Url)> links = from.Links.Select(l => (l.LinkProvider, l.LinkUrl)).ToList();

        context.Mangas.Remove(from);
        if (await context.Sync(ct, typeof(MangaMerger), "Merge: remove") is { success: false } removeError)
            return new Result(false, $"Couldn't remove the merged series: {removeError.exceptionMessage}");

        // Websites (each checked for chapters afterwards)
        List<MangaConnectorId<Manga>> added = [];
        foreach ((string name, string idOnSite, string? url, bool use) in websites)
        {
            MangaConnectorId<Manga> id = new(into, name, idOnSite, url, use);
            into.MangaConnectorIds.Add(id);
            added.Add(id);
        }

        // Names and links
        HashSet<string> known = into.AltTitles.Select(a => a.Title).Append(into.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string t in titles.Where(t => t.Length is > 0 and <= 256 && known.Add(t)))
            into.AltTitles.Add(new AltTitle("un", t));
        HashSet<string> knownLinks = into.Links.Select(l => l.LinkUrl).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((string provider, string url) in links.Where(l => knownLinks.Add(l.Url)))
            into.Links.Add(new Link(provider, url));
        Tranga.FillMissingMetadata(context, into, from);

        // Downloaded chapters: into the kept series' folder, unless it already has that chapter downloaded
        List<BaseWorker> jobs = [];
        int left = 0;
        foreach (var f in files)
        {
            Chapter? chapter = into.Chapters.FirstOrDefault(c => c.ChapterNumber == f.ChapterNumber);
            if (chapter is { Downloaded: true })
            {
                left++;
                continue;
            }
            if (chapter is null)
            {
                chapter = new Chapter(into, f.ChapterNumber, f.VolumeNumber, f.Title);
                into.Chapters.Add(chapter);
            }
            if (SafePath(chapter) is not { } target || File.Exists(target))
            {
                left++;
                continue;
            }
            chapter.FileName = Path.GetFileName(target);
            chapter.Downloaded = true;
            jobs.Add(new MoveFileOrFolderWorker(target, f.Path!));
        }

        if (await context.Sync(ct, typeof(MangaMerger), "Merge: add") is { success: false } addError)
            return new Result(false, $"The other series was removed, but saving the merged details failed: {addError.exceptionMessage}");

        jobs.AddRange(added.Select(id => new RetrieveMangaChaptersFromMangaconnectorWorker(id, Tranga.Settings.DownloadLanguage)));
        Tranga.AddWorkers(jobs);
        Log.Info($"Merged {fromId} into {into.Name}: {added.Count} websites, {jobs.Count - added.Count} chapter files moved, {left} left in place.");
        string message = $"Merged into \"{into.Name}\": {added.Count} website{(added.Count == 1 ? "" : "s")} added, " +
                         $"{jobs.Count - added.Count} downloaded chapter{(jobs.Count - added.Count == 1 ? "" : "s")} moved." +
                         (left > 0 ? $" {left} chapter file{(left == 1 ? " was" : "s were")} left in the old folder (already downloaded here, or no folder chosen)." : "");
        return new Result(true, message, added.Count, jobs.Count - added.Count, left);
    }

    /// <summary>The chapter's file path, or null if its series has no download folder</summary>
    private static string? SafePath(Chapter c)
    {
        try
        {
            return c.FullArchiveFilePath;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}
