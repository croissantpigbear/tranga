using System.Diagnostics.CodeAnalysis;
using API.Downloads;
using API.ExtraMetadata;
using API.Schema.ExtraMetadataContext;
using API.Schema.MangaContext;
using API.Schema.NotificationsContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers.PeriodicWorkers;

/// <summary>
/// Once a day (Settings → Schedules): checks series that are downloading for a dropped translation (see
/// <see cref="TranslationWatch"/>). Each series is checked about once a week, oldest check first, for up to half an hour
/// per run (MangaUpdates is asked politely, about one request a second).
/// </summary>
public class CheckTranslationsWorker(TimeSpan? interval = null, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn), IPeriodic
{
    public DateTime LastExecution { get; set; } = DateTime.UnixEpoch;
    public TimeSpan Interval { get; set; } = interval ?? TimeSpan.FromDays(1);

    private static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxRunTime = TimeSpan.FromMinutes(30);

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ExtraMetadataContext ExtraMetadataContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private NotificationsContext NotificationsContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        ExtraMetadataContext = GetContext<ExtraMetadataContext>(serviceScope);
        NotificationsContext = GetContext<NotificationsContext>(serviceScope);
    }

    private const int FindElsewherePerRun = 3;
    private static readonly TimeSpan FindElsewhereAgainAfter = TimeSpan.FromDays(7);

    /// <summary>
    /// Looks for series that look dropped or behind on the other websites; returns "Series: Website up to Ch. N" for
    /// websites that are further than the series' own websites and weren't known before
    /// </summary>
    private async Task<List<string>> FindElsewhere(Dictionary<string, string> names, DateTime startedUtc)
    {
        TranslationWatch.Settings settings = TranslationWatch.GetSettings();
        var flagged = TranslationWatch.All()
            .Where(kv => names.ContainsKey(kv.Key))
            .Select(kv => (Id: kv.Key, Entry: kv.Value, Verdict: TranslationWatch.Assess(kv.Value, settings, DateTime.UtcNow).Verdict))
            .Where(x => x.Verdict != TranslationWatch.Verdict.None
                        && (x.Entry.AlternativesCheckedUtc is null || DateTime.UtcNow - x.Entry.AlternativesCheckedUtc > FindElsewhereAgainAfter))
            .OrderBy(x => x.Entry.AlternativesCheckedUtc ?? DateTime.MinValue)
            .Take(FindElsewherePerRun)
            .ToList();
        List<string> news = [];
        foreach (var (id, entry, _) in flagged)
        {
            if (DateTime.UtcNow - startedUtc > MaxRunTime || CancellationToken.IsCancellationRequested)
                break;
            try
            {
                if (await ElsewhereFinder.Find(MangaContext, id, CancellationToken) is not { } found)
                    continue;
                TranslationWatch.SetAlternatives(id, found);
                HashSet<string> knownBefore = (entry.Alternatives ?? []).Select(a => a.Website).ToHashSet();
                double here = entry.TrangaChapter ?? 0;
                news.AddRange(found.Where(a => a.HighestChapter > here && !knownBefore.Contains(a.Website))
                    .Select(a => $"{names[id]}: {a.Website} has up to Ch. {a.HighestChapter:0.##}"));
            }
            catch (Exception e) when (!CancellationToken.IsCancellationRequested)
            {
                Log.Warn($"Looking for {names[id]} on other websites failed: {e.Message}");
            }
        }
        return news;
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        TranslationWatch.Prune(await MangaContext.Mangas.Select(m => m.Key).ToListAsync(CancellationToken));
        if (!TranslationWatch.GetSettings().Enabled)
            return [];

        // Series that are downloading from at least one website
        var series = await MangaContext.Mangas
            .Where(m => m.MangaConnectorIds.Any(id => id.UseForDownload))
            .Select(m => new { m.Key, m.Name })
            .ToListAsync(CancellationToken);
        Dictionary<string, TranslationWatch.Entry> known = TranslationWatch.All();
        DateTime now = DateTime.UtcNow;
        var due = series
            .Where(s => !known.TryGetValue(s.Key, out TranslationWatch.Entry? e) || now - e.CheckedUtc > RecheckAfter)
            .OrderBy(s => known.TryGetValue(s.Key, out TranslationWatch.Entry? e) ? e.CheckedUtc : DateTime.MinValue)
            .ToList();

        List<string> newlyDropped = [];
        int checkedCount = 0;
        foreach (var s in due)
        {
            if (DateTime.UtcNow - now > MaxRunTime || CancellationToken.IsCancellationRequested)
                break;
            try
            {
                if (await TranslationCheck.CheckOne(MangaContext, ExtraMetadataContext, s.Key, CancellationToken) == TranslationCheck.Outcome.NewlyDropped)
                    newlyDropped.Add(s.Name);
                checkedCount++;
            }
            catch (ExtraMetadataFetcher.SourceUnavailableException e)
            {
                Log.Info($"Translation check stopped, MangaUpdates unavailable: {e.Message}");
                break;
            }
            catch (Exception e) when (!CancellationToken.IsCancellationRequested)
            {
                Log.Warn($"Translation check of {s.Name} failed: {e.Message}");
            }
        }
        Log.InfoFormat("Translation check: {0} of {1} due series checked; {2} newly look dropped.", checkedCount, due.Count, newlyDropped.Count);

        // Series that look dropped or behind: look for them on the other websites (a few per run; each search takes a while)
        List<string> foundElsewhere = await FindElsewhere(series.ToDictionary(s => s.Key, s => s.Name), now);

        if (newlyDropped.Count == 0 && foundElsewhere.Count == 0)
            return [];
        if (foundElsewhere.Count > 0)
        {
            string list = string.Join("; ", foundElsewhere.Take(8)) + (foundElsewhere.Count > 8 ? $"; and {foundElsewhere.Count - 8} more" : "");
            string text = $"{list}. Add the website from the series page in Tranga.";
            await NotificationsContext.Notifications.AddAsync(new Notification("Newer chapters on another website",
                text.Length <= 512 ? text : text[..511] + "…"), CancellationToken);
        }
        if (newlyDropped.Count == 0)
        {
            if (await NotificationsContext.Sync(CancellationToken, GetType(), "Translation check") is { success: false } ex2)
                Log.Error($"Failed to save notification: {ex2.exceptionMessage}");
            return [];
        }

        string names = string.Join(", ", newlyDropped.Take(10)) + (newlyDropped.Count > 10 ? $" and {newlyDropped.Count - 10} more" : "");
        string message = $"{names} {(newlyDropped.Count == 1 ? "looks" : "look")} dropped by translators: Japan is well ahead " +
                         "and no translated chapter has come out for months. See the series page in Tranga for details.";
        await NotificationsContext.Notifications.AddAsync(new Notification(
            newlyDropped.Count == 1 ? "Translation probably dropped" : $"{newlyDropped.Count} translations probably dropped",
            message.Length <= 512 ? message : message[..511] + "…"), CancellationToken);
        if (await NotificationsContext.Sync(CancellationToken, GetType(), "Translation check") is { success: false } ex)
            Log.Error($"Failed to save notification: {ex.exceptionMessage}");
        return [];
    }
}
