using System.Diagnostics.CodeAnalysis;
using API.Schema.MangaContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers.PeriodicWorkers;

/// <summary>
/// Updates the database to reflect changes made on disk: which chapters have their file.
/// Reads each series folder once (instead of one database query, file check and save per chapter), saves once at the
/// end, and leaves a library alone when its folder can't be read (e.g. the share isn't mounted yet), so a missing disk
/// never makes Tranga think every chapter is gone and download the whole library again.
/// </summary>
public class UpdateChaptersDownloadedWorker(TimeSpan? interval = null, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn), IPeriodic
{
    public DateTime LastExecution { get; set; } = DateTime.UnixEpoch;
    public TimeSpan Interval { get; set; } = interval??TimeSpan.FromDays(1);

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        Log.Debug("Checking chapter files...");
        ProgressDescription = "Checking which chapters are on disk";
        List<Manga> mangas = await MangaContext.Mangas
            .Include(m => m.Library)
            .Include(m => m.Chapters)
            .Where(m => m.Chapters.Any())
            .ToListAsync(CancellationToken);
        int total = mangas.Sum(m => m.Chapters.Count), done = 0, changed = 0;
        Log.DebugFormat("Checking {0} chapters of {1} series...", total, mangas.Count);

        HashSet<string> unreadableLibraries = [];
        foreach (Manga manga in mangas)
        {
            CancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (manga.Library is null)
                {
                    foreach (Chapter c in manga.Chapters)
                        changed += Set(c, false, null);
                    continue;
                }
                if (!Directory.Exists(manga.Library.BasePath))
                {
                    // Not mounted / not readable: don't touch anything in it
                    if (unreadableLibraries.Add(manga.Library.BasePath))
                        Log.Warn($"Library folder {manga.Library.BasePath} can't be read; not checking its chapters this time.");
                    continue;
                }

                string folder = Path.Join(manga.Library.BasePath, manga.DirectoryName);
                HashSet<string> files = Directory.Exists(folder)
                    ? Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.Ordinal)
                    : [];

                foreach (Chapter chapter in manga.Chapters)
                {
                    if (Constants.DownloadedChaptersCheckMatchExactName)
                    {
                        // Same rule as before: a chapter counts as downloaded when the file it was saved as is there
                        changed += chapter.FileName is not null && files.Contains(chapter.FileName)
                            ? Set(chapter, true, chapter.FileName)
                            : Set(chapter, false, null);
                    }
                    else
                    {
                        // Loose matching (similar names, chapter numbers) needs the full check
                        bool before = chapter.Downloaded;
                        string? beforeName = chapter.FileName;
                        await chapter.CheckDownloaded(MangaContext, CancellationToken);
                        if (before != chapter.Downloaded || beforeName != chapter.FileName)
                            changed++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Log.Error($"Checking the chapter files of {manga.Name} failed", exception);
            }
            finally
            {
                done += manga.Chapters.Count;
                Progress = total == 0 ? 1 : (float)done / total;
                ProgressDescription = $"Checking which chapters are on disk ({done:N0} of {total:N0})";
            }
        }

        Log.InfoFormat("Checked {0} chapter files: {1} changed.", total, changed);
        if (changed > 0
            && await MangaContext.Sync(CancellationToken, GetType(), "Chapter files checked") is { success: false } e)
            Log.ErrorFormat("Failed to save database changes: {0}", e.exceptionMessage);

        return [];
    }

    /// <returns>1 if the chapter changed</returns>
    private static int Set(Chapter chapter, bool downloaded, string? fileName)
    {
        if (chapter.Downloaded == downloaded && chapter.FileName == fileName)
            return 0;
        chapter.Downloaded = downloaded;
        chapter.FileName = fileName;
        return 1;
    }
}
