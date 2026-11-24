using System.Diagnostics.CodeAnalysis;
using API.Schema.ActionsContext;
using API.Schema.ActionsContext.Actions;
using API.Schema.MangaContext;
using log4net;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace API.Workers.PeriodicWorkers;

/// <summary>
/// Settings and last result of the daily reader metadata update (reader-metadata.json next to settings.json).
/// Off by default.
/// </summary>
public static class RecentComicInfoSettings
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(RecentComicInfoSettings));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "reader-metadata.json");

    public const int MinDays = 1, MaxDays = 30, DefaultDays = 7;

    public class Data
    {
        /// <summary>Update recently downloaded chapters on a schedule</summary>
        public bool Enabled { get; set; }
        /// <summary>"Recently": chapters downloaded in the last this many days</summary>
        public int Days { get; set; } = DefaultDays;
        public DateTime? LastRunUtc { get; set; }
        /// <summary>Chapters the last run updated (queued)</summary>
        public int LastCount { get; set; }
    }

    private static Data? _data;

    public static Data Current
    {
        get
        {
            lock (FileLock)
                return Load();
        }
    }

    /// <summary>Call with FileLock held</summary>
    private static Data Load()
    {
        if (_data is not null)
            return _data;
        try
        {
            if (File.Exists(FilePath))
                _data = JsonConvert.DeserializeObject<Data>(File.ReadAllText(FilePath));
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't read {FilePath}: {e.Message}");
        }
        return _data ??= new Data();
    }

    public static void Update(Action<Data> change)
    {
        lock (FileLock)
        {
            Data d = Load();
            change(d);
            d.Days = Math.Clamp(d.Days, MinDays, MaxDays);
            try
            {
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(d, Formatting.Indented));
            }
            catch (Exception e)
            {
                Log.Warn($"Couldn't save {FilePath}: {e.Message}");
            }
        }
    }
}

/// <summary>
/// Every 24 hours (Settings → Schedules), rewrites ComicInfo.xml in chapters downloaded recently, so they pick up series
/// details (AniList, MangaUpdates, …) that arrived or changed after they were downloaded. Only when switched on in
/// Settings → Reader metadata.
/// </summary>
public class RewriteRecentComicInfoWorker(TimeSpan? interval = null, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn), IPeriodic
{
    /// <summary>Kept in reader-metadata.json, so a restart doesn't run it again early or push it back a day</summary>
    public DateTime LastExecution
    {
        get => RecentComicInfoSettings.Current.LastRunUtc ?? DateTime.UnixEpoch;
        set => RecentComicInfoSettings.Update(d => d.LastRunUtc = value);
    }

    public TimeSpan Interval { get; set; } = interval ?? TimeSpan.FromHours(24);

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private ActionsContext ActionsContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        ActionsContext = GetContext<ActionsContext>(serviceScope);
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        RecentComicInfoSettings.Data settings = RecentComicInfoSettings.Current;
        if (!settings.Enabled || !Constants.CreateComicInfoXml)
            return [];
        // A full update is already doing these
        if (RewriteComicInfoWorker.IsQueued(null))
            return [];

        DateTime since = DateTime.UtcNow - TimeSpan.FromDays(settings.Days);
        List<string> recent = await ActionsContext.Actions
            .OfType<ChapterDownloadedActionRecord>()
            .Where(a => a.PerformedAt >= since)
            .Select(a => a.ChapterId)
            .Distinct()
            .ToListAsync(CancellationToken);
        List<string> stillThere = recent.Count == 0
            ? []
            : await MangaContext.Chapters
                .Where(c => c.Downloaded && recent.Contains(c.Key))
                .Select(c => c.Key)
                .ToListAsync(CancellationToken);

        RecentComicInfoSettings.Update(d => d.LastCount = stillThere.Count);
        Log.InfoFormat("Reader metadata: updating {0} chapters downloaded in the last {1} days.", stillThere.Count, settings.Days);
        return stillThere.Count == 0 ? [] : [new RewriteComicInfoWorker(onlyChapterIds: stillThere)];
    }
}
