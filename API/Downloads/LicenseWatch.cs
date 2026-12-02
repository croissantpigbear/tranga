using log4net;
using Newtonsoft.Json;

namespace API.Downloads;

/// <summary>
/// Series whose fan translations are likely going away: officially licensed in English (MangaDex's "engtl" link), or
/// with chapters removed from MangaDex (what MangaDex does once a series is licensed). The website shows a warning on
/// these series until it's dismissed. Kept in license-watch.json next to settings.json.
/// </summary>
public static class LicenseWatch
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(LicenseWatch));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "license-watch.json");

    public class Entry
    {
        /// <summary>Official English release (publisher or app page), from MangaDex</summary>
        public string? OfficialUrl { get; set; }
        public DateTime? LicensedSinceUtc { get; set; }
        /// <summary>Chapters Tranga knew on MangaDex that MangaDex no longer lists</summary>
        public int RemovedChapters { get; set; }
        /// <summary>How many of those weren't downloaded (and now can't be, from MangaDex)</summary>
        public int RemovedNotDownloaded { get; set; }
        public DateTime? RemovedSinceUtc { get; set; }
        /// <summary>The user hid the warning; a new change (more chapters removed) shows it again</summary>
        public bool Dismissed { get; set; }
    }

    private static Dictionary<string, Entry>? _data;

    /// <summary>Call with FileLock held</summary>
    private static Dictionary<string, Entry> Data()
    {
        if (_data is not null)
            return _data;
        try
        {
            if (File.Exists(FilePath))
                _data = JsonConvert.DeserializeObject<Dictionary<string, Entry>>(File.ReadAllText(FilePath));
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't read {FilePath}: {e.Message}");
        }
        return _data ??= new Dictionary<string, Entry>();
    }

    private static void Save()
    {
        try
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(_data, Formatting.Indented));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't save {FilePath}: {e.Message}");
        }
    }

    public static Dictionary<string, Entry> All()
    {
        lock (FileLock)
            return Data().ToDictionary(kv => kv.Key, kv => Copy(kv.Value));
    }

    public static Entry? Get(string mangaId)
    {
        lock (FileLock)
            return Data().TryGetValue(mangaId, out Entry? e) ? Copy(e) : null;
    }

    private static Entry Copy(Entry e) => new()
    {
        OfficialUrl = e.OfficialUrl, LicensedSinceUtc = e.LicensedSinceUtc, RemovedChapters = e.RemovedChapters,
        RemovedNotDownloaded = e.RemovedNotDownloaded, RemovedSinceUtc = e.RemovedSinceUtc, Dismissed = e.Dismissed
    };

    /// <summary>Notes an official English release. True the first time (worth a notification).</summary>
    public static bool MarkLicensed(string mangaId, string officialUrl)
    {
        lock (FileLock)
        {
            Dictionary<string, Entry> d = Data();
            bool first = !d.TryGetValue(mangaId, out Entry? e) || e.OfficialUrl is null;
            e ??= d[mangaId] = new Entry();
            if (e.OfficialUrl == officialUrl)
                return false;
            e.OfficialUrl = officialUrl;
            e.LicensedSinceUtc ??= DateTime.UtcNow;
            if (first)
                e.Dismissed = false;
            Save();
            return first;
        }
    }

    /// <summary>
    /// Notes chapters removed from MangaDex (the current total). True when more were removed than before (worth a
    /// notification); the warning then shows again even if it was dismissed.
    /// </summary>
    public static bool MarkRemoved(string mangaId, int removed, int removedNotDownloaded)
    {
        if (removed <= 0)
            return false;
        lock (FileLock)
        {
            Dictionary<string, Entry> d = Data();
            if (!d.TryGetValue(mangaId, out Entry? e))
                e = d[mangaId] = new Entry();
            bool more = removed > e.RemovedChapters;
            e.RemovedChapters = Math.Max(e.RemovedChapters, removed);
            e.RemovedNotDownloaded = removedNotDownloaded;
            e.RemovedSinceUtc ??= DateTime.UtcNow;
            if (more)
                e.Dismissed = false;
            Save();
            return more;
        }
    }

    public static bool Dismiss(string mangaId)
    {
        lock (FileLock)
        {
            if (!Data().TryGetValue(mangaId, out Entry? e))
                return false;
            e.Dismissed = true;
            Save();
            return true;
        }
    }

    /// <summary>Forgets series that no longer exist</summary>
    public static void Prune(IEnumerable<string> existingMangaIds)
    {
        lock (FileLock)
        {
            HashSet<string> keep = existingMangaIds.ToHashSet();
            List<string> gone = Data().Keys.Where(k => !keep.Contains(k)).ToList();
            if (gone.Count == 0)
                return;
            foreach (string k in gone)
                _data!.Remove(k);
            Save();
        }
    }

    /// <summary>
    /// Chapters Tranga knows on a website that the website's current list doesn't have (by their id on the site)
    /// </summary>
    internal static List<T> Missing<T>(IEnumerable<T> known, Func<T, string> idOnSite, IEnumerable<string> listedOnSite)
    {
        HashSet<string> listed = listedOnSite.ToHashSet(StringComparer.Ordinal);
        return known.Where(k => !listed.Contains(idOnSite(k))).ToList();
    }
}
