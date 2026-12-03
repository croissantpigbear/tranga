using API.Schema.MangaContext;
using log4net;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace API.Downloads;

/// <summary>
/// The order in which series download: first come, first served. A series joins the end of the queue when it first has
/// chapters waiting, and leaves it when they're all downloaded. Chapters download series by series (lowest chapter
/// first) instead of mixing series. Websites still have their own limit, so when the first series' website is busy,
/// the next series from another website can download alongside it. The order can be changed (Activity → Queue) and is
/// kept in download-queue.json next to settings.json.
/// </summary>
public static class DownloadQueue
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(DownloadQueue));
    private static readonly Lock QueueLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "download-queue.json");
    private class State
    {
        public List<string> Order { get; set; } = [];
        /// <summary>Series whose downloads are paused</summary>
        public HashSet<string> Paused { get; set; } = [];
        /// <summary>All downloads paused</summary>
        public bool PausedAll { get; set; }
        /// <summary>How the queue is kept sorted (Manual: first added first, and moved by hand)</summary>
        public QueueSort Sort { get; set; } = QueueSort.Manual;
    }

    public enum QueueSort { Manual, Name, FewestLeft, MostLeft }

    /// <summary>How the queue is kept sorted; changing it re-sorts at the next look at the queue</summary>
    public static QueueSort Sort
    {
        get { lock (QueueLock) return Data.Sort; }
        set { lock (QueueLock) { Data.Sort = value; Save(); } }
    }

    /// <summary>
    /// The order for a sort (stable: series that compare equal keep their order). Series without a count or name sort last.
    /// </summary>
    internal static List<string> Sorted(IReadOnlyList<string> order, QueueSort sort, IReadOnlyDictionary<string, int>? chaptersLeft,
        IReadOnlyDictionary<string, string>? names)
    {
        IEnumerable<(string Id, int Index)> items = order.Select((id, i) => (id, i));
        IOrderedEnumerable<(string Id, int Index)>? sorted = sort switch
        {
            QueueSort.Name when names is not null => items.OrderBy(x => names.TryGetValue(x.Id, out string? n) ? n : "\uffff",
                StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CompareOptions.IgnoreCase)),
            QueueSort.FewestLeft when chaptersLeft is not null => items.OrderBy(x => chaptersLeft.GetValueOrDefault(x.Id, int.MaxValue)),
            QueueSort.MostLeft when chaptersLeft is not null => items.OrderByDescending(x => chaptersLeft.GetValueOrDefault(x.Id, -1)),
            _ => null
        };
        return sorted is null ? order.ToList() : sorted.ThenBy(x => x.Index).Select(x => x.Id).ToList();
    }

    private static State? _state;

    private static State Data
    {
        get
        {
            if (_state is not null)
                return _state;
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath).TrimStart();
                    // The first version stored only the order, as a list
                    _state = json.StartsWith('[')
                        ? new State { Order = JsonConvert.DeserializeObject<List<string>>(json) ?? [] }
                        : JsonConvert.DeserializeObject<State>(json);
                }
            }
            catch (Exception e)
            {
                Log.Warn($"Couldn't read {FilePath}: {e.Message}");
            }
            return _state ??= new State();
        }
    }

    private static List<string> Order => Data.Order;

    private static void Save()
    {
        try
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(Data));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't save {FilePath}: {e.Message}");
        }
    }

    /// <summary>No new downloads start while true (running ones finish)</summary>
    public static bool PausedAll
    {
        get { lock (QueueLock) return Data.PausedAll; }
        set { lock (QueueLock) { Data.PausedAll = value; Save(); } }
    }

    public static bool IsPaused(string mangaId)
    {
        lock (QueueLock)
            return Data.Paused.Contains(mangaId);
    }

    /// <summary>Pauses or resumes one series (it keeps its place in the queue)</summary>
    public static void SetPaused(string mangaId, bool paused)
    {
        lock (QueueLock)
        {
            if (paused ? Data.Paused.Add(mangaId) : Data.Paused.Remove(mangaId))
                Save();
        }
    }

    /// <summary>
    /// Brings the queue in line with the series that have chapters waiting (keeps their order, adds new ones at the end,
    /// removes finished ones) and returns each series' position (0 = next).
    /// </summary>
    /// <param name="waitingMangaIds">Manga.Key of every series with chapters waiting, including ones downloading now</param>
    /// <param name="chaptersLeft">Chapters waiting per series (for the "fewest/most left" sorts)</param>
    /// <param name="names">Series names (for the A–Z sort)</param>
    public static Dictionary<string, int> Sync(IEnumerable<string> waitingMangaIds, IReadOnlyDictionary<string, int>? chaptersLeft = null,
        IReadOnlyDictionary<string, string>? names = null)
    {
        lock (QueueLock)
        {
            HashSet<string> waiting = waitingMangaIds.ToHashSet();
            List<string> order = Order;
            int before = order.Count;
            int removed = order.RemoveAll(id => !waiting.Contains(id));
            HashSet<string> queued = order.ToHashSet();
            List<string> added = waiting.Where(id => !queued.Contains(id)).ToList();
            order.AddRange(added);
            bool changed = removed > 0 || added.Count > 0;
            if (changed)
                Log.Debug($"Download queue: {before} → {order.Count} series ({added.Count} added, {removed} finished)");
            if (Data.Sort != QueueSort.Manual && Sorted(order, Data.Sort, chaptersLeft, names) is { } sorted && !sorted.SequenceEqual(order))
            {
                order.Clear();
                order.AddRange(sorted);
                changed = true;
            }
            if (changed)
                Save();
            return order.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        }
    }

    /// <summary>What the current sort needs: chapters waiting per series, and names (only for the A–Z sort)</summary>
    public static async Task<(Dictionary<string, int> ChaptersLeft, Dictionary<string, string>? Names)> SortInfo(MangaContext context,
        IEnumerable<MangaConnectorId<Chapter>> waiting, CancellationToken ct)
    {
        Dictionary<string, int> left = waiting.GroupBy(ch => ch.Obj.ParentMangaId)
            .ToDictionary(g => g.Key, g => g.Select(ch => ch.ObjId).Distinct().Count());
        if (Sort != QueueSort.Name)
            return (left, null);
        List<string> ids = left.Keys.ToList();
        Dictionary<string, string> names = await context.Mangas.Where(m => ids.Contains(m.Key))
            .ToDictionaryAsync(m => m.Key, m => m.Name, ct);
        return (left, names);
    }

    /// <summary>Series in download order (Manga.Key)</summary>
    public static List<string> Snapshot()
    {
        lock (QueueLock)
            return Order.ToList();
    }

    /// <summary>Moves a series to a position in the queue (0 = next; beyond the end = last)</summary>
    /// <returns>False if the series isn't in the queue</returns>
    public static bool Move(string mangaId, int position)
    {
        lock (QueueLock)
        {
            List<string> order = Order;
            if (!order.Remove(mangaId))
                return false;
            order.Insert(Math.Clamp(position, 0, order.Count), mangaId);
            Data.Sort = QueueSort.Manual; // moved by hand: keep this order
            Save();
            return true;
        }
    }
}
