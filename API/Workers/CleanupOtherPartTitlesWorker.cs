using System.Diagnostics.CodeAnalysis;
using API.ExtraMetadata;
using API.Schema.ExtraMetadataContext;
using API.Schema.MangaContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers;

/// <summary>
/// One-off clean-up (runs once after updating): before Tranga-Plus filtered them, AniList synonyms naming other parts of a
/// franchise ("Gacha Gacha: Secret" on Gacha Gacha ~Capsule~) were copied onto series as alternative titles. They made
/// Tranga mistake one part for another. Removes alternative titles that came from AniList's synonyms and name another
/// part (<see cref="ExtraMetadataStore.IsOtherPartTitle"/>). Done once; remembered in cleanups.json.
/// </summary>
public class CleanupOtherPartTitlesWorker(IEnumerable<BaseWorker>? dependsOn = null) : BaseWorkerWithContexts(dependsOn)
{
    private const string CleanupName = "other-part-alt-titles";

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ExtraMetadataContext ExtraMetadataContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        ExtraMetadataContext = GetContext<ExtraMetadataContext>(serviceScope);
    }

    /// <summary>Queues the clean-up if it hasn't been done yet</summary>
    public static void QueueIfNeeded()
    {
        if (!OneOffCleanups.IsDone(CleanupName))
            Tranga.AddWorker(new CleanupOtherPartTitlesWorker());
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        Dictionary<string, string> extra = await ExtraMetadataContext.Entries.AsNoTracking()
            .ToDictionaryAsync(e => e.MangaId, e => e.Data, CancellationToken);
        List<string> withExtra = extra.Keys.ToList();
        List<Manga> mangas = await MangaContext.Mangas.Include(m => m.AltTitles)
            .Where(m => withExtra.Contains(m.Key) && m.AltTitles.Any())
            .ToListAsync(CancellationToken);

        int removed = 0, series = 0;
        foreach (Manga manga in mangas)
        {
            if (ExtraMetadataStore.Parse(extra[manga.Key])?.AniList is not { } al)
                continue;
            HashSet<string> synonyms = al.Synonyms.Select(s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<AltTitle> wrong = OtherPartTitles(manga.Name, al.TitleRomaji ?? al.TitleEnglish, synonyms,
                manga.AltTitles.Select(a => (a, a.Title))).ToList();
            if (wrong.Count == 0)
                continue;
            foreach (AltTitle t in wrong)
                manga.AltTitles.Remove(t);
            removed += wrong.Count;
            series++;
            Log.Info($"{manga.Name}: removed alternative titles naming other parts: {string.Join(", ", wrong.Select(t => t.Title))}");
        }

        if (removed > 0 && await MangaContext.Sync(CancellationToken, GetType(), "Remove other parts' titles") is { success: false } e)
        {
            Log.Error($"Couldn't remove other parts' alternative titles: {e.exceptionMessage}");
            return []; // try again next start
        }
        Log.Info($"Clean-up done: {removed} alternative titles naming other parts removed from {series} series.");
        OneOffCleanups.MarkDone(CleanupName);
        return [];
    }

    /// <summary>The alternative titles that are AniList synonyms naming another part of the franchise</summary>
    internal static IEnumerable<T> OtherPartTitles<T>(string seriesName, string? franchiseTitle, IReadOnlySet<string> aniListSynonyms,
        IEnumerable<(T Item, string Title)> altTitles) =>
        altTitles.Where(a => aniListSynonyms.Contains(a.Title.Trim()) && ExtraMetadataStore.IsOtherPartTitle(a.Title, franchiseTitle, seriesName))
            .Select(a => a.Item);
}

/// <summary>Which one-off clean-ups have been done (cleanups.json next to settings.json)</summary>
public static class OneOffCleanups
{
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "cleanups.json");

    private static HashSet<string> Read()
    {
        try
        {
            return File.Exists(FilePath)
                ? Newtonsoft.Json.JsonConvert.DeserializeObject<HashSet<string>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch
        {
            return [];
        }
    }

    public static bool IsDone(string name)
    {
        lock (FileLock)
            return Read().Contains(name);
    }

    public static void MarkDone(string name)
    {
        lock (FileLock)
        {
            HashSet<string> done = Read();
            if (done.Add(name))
                File.WriteAllText(FilePath, Newtonsoft.Json.JsonConvert.SerializeObject(done));
        }
    }
}
