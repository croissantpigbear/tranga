using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using API.MangaConnectors;
using API.MangaDownloadClients;
using API.Schema.MangaContext;
using API.Schema.MangaContext.MetadataFetchers;
using API.Workers;
using API.Workers.MangaDownloadWorkers;
using API.Workers.PeriodicWorkers;
using API.Workers.PeriodicWorkers.MaintenanceWorkers;
using log4net;
using Microsoft.EntityFrameworkCore;

namespace API;

public static class Tranga
{
    
    internal static IServiceProvider? ServiceProvider { get; set; }
    
    private static readonly ILog Log = LogManager.GetLogger(typeof(Tranga));
    internal static readonly MetadataFetcher[] MetadataFetchers = [new MyAnimeList()];
    internal static readonly MangaConnector[] BuiltInMangaConnectors = [new Global(), new MangaDex()];

    /// <summary>
    /// Built-in websites that were removed (outdated; FMD2 modules cover these sites now). Their classes stay because the
    /// database model knows them. Manga linked to them are kept and moved to an uploaded module for the same site when
    /// there is one (<see cref="RelinkRetiredWebsitesWorker"/>).
    /// </summary>
    internal static readonly string[] RetiredMangaConnectorNames = ["AsuraComic", "Mangaworld", "WeebCentral"];
    /// <summary>Built-in websites plus those added by uploaded FMD2 Lua modules</summary>
    internal static MangaConnector[] MangaConnectors => [.. BuiltInMangaConnectors, .. API.LuaModules.LuaModuleStore.Connectors];
    // Not readonly: TrangaSettings is a struct, and its Set... methods would otherwise only change a temporary copy
    // (saved to settings.json, but not used until the next restart)
    internal static TrangaSettings Settings = TrangaSettings.Load();
    
    // ReSharper disable MemberCanBePrivate.Global
    internal static readonly UpdateMetadataWorker UpdateMetadataWorker = new ();
    internal static readonly SendNotificationsWorker SendNotificationsWorker = new();
    internal static readonly UpdateChaptersDownloadedWorker UpdateChaptersDownloadedWorker = new();
    internal static readonly CheckForNewChaptersWorker CheckForNewChaptersWorker = new();
    internal static readonly CleanupMangaCoversWorker CleanupMangaCoversWorker = new();
    internal static readonly StartNewChapterDownloadsWorker StartNewChapterDownloadsWorker = new();
    internal static readonly RemoveOldNotificationsWorker RemoveOldNotificationsWorker = new();
    internal static readonly UpdateCoversWorker UpdateCoversWorker = new();
    internal static readonly CleanupMangaconnectorIdsWithoutConnector CleanupMangaconnectorIdsWithoutConnector = new();
    internal static readonly FillExtraMetadataWorker FillExtraMetadataWorker = new();
    internal static readonly SyncKavitaCoversWorker SyncKavitaCoversWorker = new();
    internal static readonly CheckLuaUpdatesWorker CheckLuaUpdatesWorker = new();
    internal static readonly RewriteRecentComicInfoWorker RewriteRecentComicInfoWorker = new();
    internal static readonly CheckOfficialReleasesWorker CheckOfficialReleasesWorker = new();
    internal static readonly CheckTranslationsWorker CheckTranslationsWorker = new();
    // ReSharper restore MemberCanBePrivate.Global

    internal static readonly RateLimitHandler RateLimitHandler = new();

    /// <summary>True until the start-up jobs are done (the website shows a "starting" notice meanwhile)</summary>
    public static bool Starting { get; private set; } = true;
    public static readonly DateTime StartedUtc = DateTime.UtcNow;
    internal static void StartupFinished() => Starting = false;

    internal static void StartupTasks()
    {
        API.Scheduling.TaskSchedules.Apply();
        // Start-up jobs run now, whenever they last ran
        AddWorker(SendNotificationsWorker, runNow: true);
        AddWorker(CleanupMangaconnectorIdsWithoutConnector, runNow: true);
        AddWorker(CleanupMangaCoversWorker, runNow: true);
        
        if(Constants.UpdateChaptersDownloadedBeforeStarting)
            AddWorker(UpdateChaptersDownloadedWorker, runNow: true);
        
        Log.Info("Waiting for startup to complete...");
        while (RunningWorkers.Any(w => w.Key.State < WorkerExecutionState.Completed))
            Thread.Sleep(1000);
        Log.Info("Start complete!");
        // The daily check just ran: don't run it again straight away when the scheduled jobs start
        if (Constants.UpdateChaptersDownloadedBeforeStarting)
            UpdateChaptersDownloadedWorker.LastExecution = DateTime.UtcNow;
        // After startup (it may read websites): move manga off removed built-in websites
        RelinkRetiredWebsitesWorker.Queue();
        CleanupOtherPartTitlesWorker.QueueIfNeeded();
        FillYearsWorker.QueueIfNeeded();
    }

    internal static void AddDefaultWorkers()
    {
        API.Scheduling.TaskSchedules.Apply();
        AddWorker(UpdateMetadataWorker);
        AddWorker(CheckForNewChaptersWorker);
        AddWorker(StartNewChapterDownloadsWorker);
        AddWorker(RemoveOldNotificationsWorker);
        AddWorker(UpdateCoversWorker);
        AddWorker(FillExtraMetadataWorker);
        AddWorker(SyncKavitaCoversWorker);
        AddWorker(CheckLuaUpdatesWorker);
        AddWorker(RewriteRecentComicInfoWorker);
        AddWorker(CheckOfficialReleasesWorker);
        AddWorker(CheckTranslationsWorker);
        
        if(Constants.UpdateChaptersDownloadedBeforeStarting)
            AddWorker(UpdateChaptersDownloadedWorker);
    }

    internal static bool TryGetMangaConnector(string name, [NotNullWhen(true)]out MangaConnector? mangaConnector)
    {
        mangaConnector =
            MangaConnectors.FirstOrDefault(c => c.Name.Equals(name, StringComparison.InvariantCultureIgnoreCase));
        return mangaConnector != null;
    }
    
    internal static readonly ConcurrentDictionary<IPeriodic, Task> PeriodicWorkers = new ();

    /// <param name="worker"></param>
    /// <param name="runNow">A scheduled job runs straight away even if it isn't due (start-up jobs)</param>
    public static void AddWorker(BaseWorker worker, bool runNow = false)
    {
        Log.DebugFormat("Adding Worker {0}", worker);
        if (worker is not IPeriodic periodic)
        {
            KnownWorkers.TryAdd(worker, 0);
            StartWorker(worker, RemoveFromKnownWorkers(worker));
            return;
        }
        if (PeriodicWorkers.ContainsKey(periodic))
        {
            // Already scheduled (e.g. a start-up job that is also a regular job): run it if asked, don't schedule it twice
            if (runNow)
                API.Scheduling.TaskSchedules.RunNow(periodic);
            return;
        }
        KnownWorkers.TryAdd(worker, 0);
        // When it last ran before this start: a restart doesn't run every job again, only the ones that are due
        if (API.Scheduling.LastRuns.Get(worker) is { } lastRun && lastRun > periodic.LastExecution && lastRun <= DateTime.UtcNow)
            periodic.LastExecution = lastRun;
        bool due = runNow || periodic.NextExecution <= DateTime.UtcNow;
        if (due)
            StartWorker(worker);
        else
            Log.InfoFormat("{0} isn't due until {1:u} (last ran {2:u})", worker.GetType().Name, periodic.NextExecution, periodic.LastExecution);
        AddPeriodicWorker(worker, periodic, due ? DateTime.UtcNow : periodic.LastExecution);
    }

    private static void AddPeriodicWorker(BaseWorker worker, IPeriodic periodic, DateTime from)
    {
        Log.DebugFormat("Adding Periodic {0}", worker);
        Task periodicTask = RefreshedPeriodicTask(worker, periodic, from);
        PeriodicWorkers.TryAdd((worker as IPeriodic)!, periodicTask);
        periodicTask.Start();
    }

    /// <param name="from">The interval counts from here (the last run, or now if it was just started)</param>
    private static Task RefreshedPeriodicTask(BaseWorker worker, IPeriodic periodic, DateTime from) => new (() =>
    {
        Log.DebugFormat("Waiting until {0:u} for next run of {1}", from + periodic.Interval, worker);
        // Waits in short steps so a changed interval (Settings → Schedules) or "Run now" applies straight away
        while (DateTime.UtcNow < from + periodic.Interval && !API.Scheduling.TaskSchedules.TakeRunNow(periodic))
            Thread.Sleep(TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, periodic.Interval.TotalSeconds))));
        StartWorker(worker, RefreshTask(worker, periodic));
    });

    private static Action RefreshTask(BaseWorker worker, IPeriodic periodic) => () =>
    {
        if (worker.State < WorkerExecutionState.Created) //Failed
        {
            Log.DebugFormat("Task {0} failed. Not refreshing.", worker);
            return;
        } 
        Log.DebugFormat("Refreshing {0}", worker);
        Task periodicTask = RefreshedPeriodicTask(worker, periodic, DateTime.UtcNow);
        PeriodicWorkers.AddOrUpdate((worker as IPeriodic)!, periodicTask, (_, _) => periodicTask);
        periodicTask.Start();
    };

    private static Action RemoveFromKnownWorkers(BaseWorker worker) => () => KnownWorkers.TryRemove(worker, out _);
    
    public static void AddWorkers(IEnumerable<BaseWorker> workers)
    {
        foreach (BaseWorker baseWorker in workers)
            AddWorker(baseWorker);
    }

    // Jobs add and remove themselves from many threads at once (a plain HashSet got corrupted under a busy download
    // queue, and reading it then failed or never finished): a concurrent dictionary used as a set
    private static readonly ConcurrentDictionary<BaseWorker, byte> KnownWorkers = new();
    public static BaseWorker[] GetKnownWorkers() => KnownWorkers.Keys.ToArray();
    private static readonly ConcurrentDictionary<BaseWorker, Task<BaseWorker[]>> RunningWorkers = new();
    public static BaseWorker[] GetRunningWorkers() => RunningWorkers.Keys.ToArray();
    
    internal static void StartWorker(BaseWorker worker, Action? finishedCallback = null)
    {
        Log.DebugFormat("Starting {0}", worker);
        if (ServiceProvider is null)
        {
            Log.Fatal("ServiceProvider is null");
            return;
        }
        Action afterWorkCallback = DefaultAfterWork(worker, finishedCallback);

        while (RunningWorkers.Count > Settings.MaxConcurrentWorkers)
        {
            Log.WarnFormat("{0}: Max worker concurrency reached ({1})! Waiting {2}ms...", worker, Settings.MaxConcurrentWorkers, Settings.WorkCycleTimeoutMs);
            Thread.Sleep(Settings.WorkCycleTimeoutMs);
        }

        if (worker is BaseWorkerWithContexts withContexts)
        {
            RunningWorkers.TryAdd(withContexts, withContexts.DoWork(ServiceProvider.CreateScope(), afterWorkCallback));
        }
        else
        {
            RunningWorkers.TryAdd(worker, worker.DoWork(afterWorkCallback));
        }
    }

    private static Action DefaultAfterWork(BaseWorker worker, Action? callback = null) => () =>
    {
        Log.DebugFormat("DefaultAfterWork {0}", worker);
        try
        {
            if (RunningWorkers.TryGetValue(worker, out Task<BaseWorker[]>? task))
            {
                if (!task.IsCompleted)
                {
                    Log.DebugFormat("Waiting for Children to exit {0}", worker);
                    task.Wait();
                }
                if (task.IsCompletedSuccessfully)
                {
                    Log.DebugFormat("Children done {0}", worker);
                    BaseWorker[] newWorkers = task.Result;
                    Log.DebugFormat("{0} created {1} new Workers.", worker, newWorkers.Length);
                    AddWorkers(newWorkers);
                }else
                {
                    Exception? error = task.Exception?.GetBaseException();
                    string reason = error is null ? "cancelled (took too long)" : $"{error.GetType().Name}: {error.Message}";
                    Log.Warn($"Worker failed: {worker}: {reason}", error);
                }
            }
            RunningWorkers.Remove(worker, out _);
        }
        catch (Exception e)
        {
            Log.Error(e);
        }
        callback?.Invoke();
    };

    internal static void StopWorker(BaseWorker worker)
    {
        Log.DebugFormat("Stopping {0}", worker);
        if(worker is IPeriodic periodicWorker)
            PeriodicWorkers.Remove(periodicWorker, out _);
        worker.Cancel();
        RunningWorkers.Remove(worker, out _);
    }
    
    /// <summary>
    /// Fills metadata of an existing <paramref name="manga"/> that is still empty, using freshly retrieved <paramref name="from"/>.
    /// Existing values are never overwritten, collections are only filled when they are empty.
    /// </summary>
    internal static void FillMissingMetadata(MangaContext context, Manga manga, Manga from)
    {
        if (manga.Year is null && from.Year is not null)
            context.Entry(manga).Property(m => m.Year).CurrentValue = from.Year;

        if (string.IsNullOrWhiteSpace(manga.Description) && !string.IsNullOrWhiteSpace(from.Description))
            manga.Description = from.Description;

        if (manga.Authors.Count == 0 && from.Authors.Count > 0)
            foreach (Author author in from.Authors.DistinctBy(a => a.Key))
                manga.Authors.Add(context.Authors.Find(author.Key) ?? author);

        if (manga.MangaTags.Count == 0 && from.MangaTags.Count > 0)
            foreach (MangaTag tag in from.MangaTags.DistinctBy(t => t.Tag))
                manga.MangaTags.Add(context.Tags.Find(tag.Tag) ?? tag);

        // Links and AltTitles are owned by a single Manga: create new instances
        if (manga.Links.Count == 0 && from.Links.Count > 0)
            foreach (Link link in from.Links)
                manga.Links.Add(new Link(link.LinkProvider, link.LinkUrl));

        if (manga.AltTitles.Count == 0 && from.AltTitles.Count > 0)
            foreach (AltTitle altTitle in from.AltTitles)
                manga.AltTitles.Add(new AltTitle(altTitle.Language, altTitle.Title));
    }

    internal static async Task<(Manga manga, MangaConnectorId<Manga> id)?> AddMangaToContext(this MangaContext context, (Manga, MangaConnectorId<Manga>) addManga, CancellationToken token) =>
        await AddMangaToContext(context, addManga.Item1, addManga.Item2, token);

    /// <summary>"Destiny Lovers (2019)" if the year tells it apart, otherwise "Destiny Lovers (2)", "(3)", …</summary>
    private static async Task<string> DistinctName(MangaContext context, Manga manga, CancellationToken token)
    {
        string baseName = manga.Name.Length > 500 ? manga.Name[..500] : manga.Name;
        List<string> taken = await context.Mangas.Where(m => m.Name.StartsWith(baseName)).Select(m => m.Name).ToListAsync(token);
        if (manga.Year is { } year && !taken.Contains($"{baseName} ({year})")
            && !await context.Mangas.AnyAsync(m => m.Name == baseName && m.Year == year, token))
            return $"{baseName} ({year})";
        int n = 2;
        while (taken.Contains($"{baseName} ({n})"))
            n++;
        return $"{baseName} ({n})";
    }

    internal static async Task<(Manga manga, MangaConnectorId<Manga> id)?> AddMangaToContext(this MangaContext context, Manga addManga, MangaConnectorId<Manga> addMcId, CancellationToken token)
    {
        context.ChangeTracker.Clear();
        Log.DebugFormat("Adding Manga to Context: {0}", addManga);
        (Manga, MangaConnectorId<Manga>)? result;
        if (await context.FindMangaLike(addManga, token, addMcId) is { } mangaId)
        {
            Manga manga = await context.MangaIncludeAll().FirstAsync(m => m.Key == mangaId, token);
            Log.DebugFormat("Merging with existing Manga: {0}", manga);

            // Check for existing MangaConnectorId to avoid duplicate key tracking conflict
            var existingMcId = manga.MangaConnectorIds
                .FirstOrDefault(id => id.MangaConnectorName == addMcId.MangaConnectorName 
                                      && id.IdOnConnectorSite == addMcId.IdOnConnectorSite);

            MangaConnectorId<Manga> mcIdToUse;
            if (existingMcId == null)
            {
                // Create new if not exists (matches original constructor signature)
                mcIdToUse = new MangaConnectorId<Manga>(manga, addMcId.MangaConnectorName, addMcId.IdOnConnectorSite, addMcId.WebsiteUrl, addMcId.UseForDownload);
                manga.MangaConnectorIds.Add(mcIdToUse);
                Log.DebugFormat("Added new MangaConnectorId for {0}", addMcId.MangaConnectorName);
            }
            else
            {
                // Reuse existing; recreate if URL changed (init-only safe via constructor)
                mcIdToUse = existingMcId;
                if (existingMcId.WebsiteUrl != addMcId.WebsiteUrl)
                {
                    // Recreate with constructor (sets init-only WebsiteUrl)
                    var updatedMcId = new MangaConnectorId<Manga>(manga, existingMcId.MangaConnectorName, existingMcId.IdOnConnectorSite, addMcId.WebsiteUrl, existingMcId.UseForDownload);
                    manga.MangaConnectorIds.Remove(existingMcId);
                    manga.MangaConnectorIds.Add(updatedMcId);
                    mcIdToUse = updatedMcId;
                    Log.DebugFormat("Updated/Recreated MangaConnectorId for {0} (URL changed)", addMcId.MangaConnectorName);
                }
            }

            FillMissingMetadata(context, manga, addManga);

            result = (manga, mcIdToUse);
        }
        else
        {
            Log.Debug("Manga does not exist yet.");
            if (await context.Mangas.AnyAsync(m => m.Key == addManga.Key, token))
            {
                // A different series with exactly the same name as one already here (e.g. two "Destiny Lovers" with
                // different stories): give it its own key, and a name that tells them apart in the library, folders
                // and readers (Kavita groups series by name)
                string name = await DistinctName(context, addManga, token);
                string key = TokenGen.CreateToken(typeof(Manga), addManga.Name, addMcId.MangaConnectorName, addMcId.IdOnConnectorSite);
                Log.Info($"\"{addManga.Name}\" from {addMcId.MangaConnectorName} is a different series with the same name; adding it as \"{name}\"");
                Manga renamed = addManga.CopyAs(key, name);
                MangaConnectorId<Manga> renamedId = new(renamed, addMcId.MangaConnectorName, addMcId.IdOnConnectorSite, addMcId.WebsiteUrl, addMcId.UseForDownload);
                renamed.MangaConnectorIds.Add(renamedId);
                addManga = renamed;
                addMcId = renamedId;
            }
            IEnumerable<MangaTag> mergedTags = addManga.MangaTags.Select(mt =>
            {
                MangaTag? inDb = context.Tags.Find(mt.Tag);
                return inDb ?? mt;
            });
            addManga.MangaTags = mergedTags.ToList();

            IEnumerable<Author> mergedAuthors = addManga.Authors.Select(ma =>
            {
                Author? inDb = context.Authors.Find(ma.Key);
                return inDb ?? ma;
            });
            addManga.Authors = mergedAuthors.ToList();
            
            // Name the series folder according to the folder naming scheme (default: the title, as before)
            try
            {
                addManga.SetDirectoryName(API.Naming.NamingFormatter.SeriesFolderName(API.Naming.SeriesNamingSettings.SeriesFolderScheme, addManga));
            }
            catch (Exception e)
            {
                Log.Warn("Could not apply series folder naming scheme, using the title.", e);
            }
            // Never share a folder with another series (their chapter files would mix)
            string folder = addManga.DirectoryName;
            List<string> taken = await context.Mangas.Where(m => m.DirectoryName.ToLower().StartsWith(folder.ToLower()))
                .Select(m => m.DirectoryName.ToLower()).ToListAsync(token);
            for (int n = 2; taken.Contains(addManga.DirectoryName.ToLower()); n++)
                addManga.SetDirectoryName($"{folder} ({n})");
            context.Mangas.Add(addManga);
            result = (addManga, addMcId);
        }
        
        if (await context.Sync(token, reason: "AddMangaToContext") is { success: false })
            return null;

        DownloadCoverFromMangaconnectorWorker downloadCoverWorker = new (result.Value.Item2);
        AddWorker(downloadCoverWorker);
        
        return result;
    }
}
