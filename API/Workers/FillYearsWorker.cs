using System.Diagnostics.CodeAnalysis;
using API.ExtraMetadata;
using API.Naming;
using API.Schema.ExtraMetadataContext;
using API.Schema.MangaContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers;

/// <summary>
/// One-off (runs once after updating): series added before Tranga-Plus saved the year it found on MangaUpdates or
/// AniList get that year, and their folder is renamed to match if it has its automatic name ("Title ()" or "Title" →
/// "Title (2019)" with a scheme that includes the year). Remembered in cleanups.json.
/// </summary>
public class FillYearsWorker(IEnumerable<BaseWorker>? dependsOn = null) : BaseWorkerWithContexts(dependsOn)
{
    private const string CleanupName = "fill-years";

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ExtraMetadataContext ExtraMetadataContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        ExtraMetadataContext = GetContext<ExtraMetadataContext>(serviceScope);
    }

    public static void QueueIfNeeded()
    {
        if (!OneOffCleanups.IsDone(CleanupName))
            Tranga.AddWorker(new FillYearsWorker());
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        Dictionary<string, uint> years = (await ExtraMetadataContext.Entries.AsNoTracking()
                .Select(e => new { e.MangaId, e.Data }).ToListAsync(CancellationToken))
            .Select(e => (e.MangaId, Year: ExtraMetadataStore.Parse(e.Data) is { } d ? SeriesFolderUpdater.YearFrom(d) : null))
            .Where(e => e.Year is not null)
            .ToDictionary(e => e.MangaId, e => e.Year!.Value);
        List<string> ids = years.Keys.ToList();
        List<Manga> mangas = await MangaContext.MangaWithMetadata()
            .Where(m => m.Year == null && ids.Contains(m.Key))
            .ToListAsync(CancellationToken);

        List<BaseWorker> moves = [];
        foreach (Manga manga in mangas)
        {
            MangaContext.Entry(manga).Property(m => m.Year).CurrentValue = years[manga.Key];
            if (SeriesFolderUpdater.AfterYearFound(manga) is { } move)
                moves.Add(move);
        }
        if (mangas.Count > 0 && await MangaContext.Sync(CancellationToken, GetType(), "Fill in years") is { success: false } e)
        {
            Log.Error($"Couldn't save the years: {e.exceptionMessage}");
            return []; // try again next start
        }
        Log.Info($"Years filled in for {mangas.Count} series; {moves.Count} folders renamed to match.");
        OneOffCleanups.MarkDone(CleanupName);
        return moves.ToArray();
    }
}
