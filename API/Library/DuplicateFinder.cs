using API.Schema.MangaContext;
using log4net;
using Newtonsoft.Json;

namespace API.Library;

/// <summary>
/// Finds series in the library that look like the same one (added twice, e.g. from two websites under different names),
/// using the same rules as adding a series (<see cref="MangaContext.MatchSeries"/>) plus the MangaUpdates entry Tranga
/// found for each. Pairs the user marked as "not duplicates" are left out (duplicates-ignored.json).
/// </summary>
public static class DuplicateFinder
{
    /// <param name="Key">Manga.Key</param>
    /// <param name="Name">Series name</param>
    /// <param name="AltTitles">Alternative titles</param>
    /// <param name="Links">Link URLs</param>
    /// <param name="Pages">(website, id on the website) of each download link</param>
    /// <param name="MangaUpdatesId">The MangaUpdates entry (from the extra details or a link), if known</param>
    public record Series(string Key, string Name, IReadOnlyCollection<string> AltTitles, IReadOnlyCollection<string> Links,
        IReadOnlyCollection<(string Website, string Id)> Pages, long? MangaUpdatesId);

    public record Pair(string A, string B, List<string> Reasons);

    /// <summary>Pairs of series that look like the same one, with why</summary>
    public static List<Pair> FindPairs(IReadOnlyList<Series> library, ISet<string>? ignored = null)
    {
        // Candidates: series sharing a MangaUpdates entry, a series link, a name, or one's name as the other's alt title
        Dictionary<string, List<int>> index = new();
        void Add(string key, int i)
        {
            if (!index.TryGetValue(key, out List<int>? list))
                index[key] = list = [];
            if (list.Count == 0 || list[^1] != i)
                list.Add(i);
        }
        for (int i = 0; i < library.Count; i++)
        {
            Series s = library[i];
            if (s.MangaUpdatesId is { } mu)
                Add($"mu:{mu}", i);
            foreach (string link in s.Links.Where(MangaContext.IsSeriesLink))
                Add($"link:{MangaContext.NormalizeLink(link)}", i);
            foreach (string title in s.AltTitles.Prepend(s.Name).Select(MangaContext.NormalizeTitle).Where(t => t.Length > 0).Distinct())
                Add($"title:{title}", i);
        }

        HashSet<(int, int)> candidates = [];
        foreach (List<int> group in index.Values.Where(g => g.Count is > 1 and <= 50)) // a title shared by 50+ series is noise
            for (int x = 0; x < group.Count; x++)
                for (int y = x + 1; y < group.Count; y++)
                    candidates.Add(group[x] < group[y] ? (group[x], group[y]) : (group[y], group[x]));

        List<Pair> pairs = [];
        foreach ((int x, int y) in candidates.OrderBy(c => c.Item1).ThenBy(c => c.Item2))
        {
            Series a = library[x], b = library[y];
            if (ignored?.Contains(IgnoreKey(a.Key, b.Key)) == true)
                continue;
            if (Reasons(a, b) is { Count: > 0 } reasons)
                pairs.Add(new Pair(a.Key, b.Key, reasons));
        }
        return pairs;
    }

    /// <summary>Why two series look like the same one (empty: they don't)</summary>
    internal static List<string> Reasons(Series a, Series b)
    {
        // "Title" and "Title [R18]" / "Title (Colored)" are separate editions, even on the same MangaUpdates entry
        bool sameEdition = MangaContext.EditionTags(a.Name).SetEquals(MangaContext.EditionTags(b.Name));
        bool sameMangaUpdates = a.MangaUpdatesId is { } ma && b.MangaUpdatesId is { } mb && ma == mb;
        if (a.MangaUpdatesId is not null && b.MangaUpdatesId is not null && !sameMangaUpdates)
            return [];
        // Two different pages on the same website are different series, unless MangaUpdates says otherwise
        // (websites sometimes have a series twice)
        bool differentPageSameSite = a.Pages.Any(pa => b.Pages.Any(pb => pa.Website == pb.Website && pa.Id != pb.Id))
                                     && !a.Pages.Any(pa => b.Pages.Any(pb => pa.Website == pb.Website && pa.Id == pb.Id));

        List<string> reasons = [];
        if (sameMangaUpdates && sameEdition)
            reasons.Add("Same MangaUpdates entry");
        if (!differentPageSameSite || reasons.Count > 0)
        {
            MangaContext.SeriesFacts fa = new(a.Key, a.Name, a.AltTitles, a.Links), fb = new(b.Key, b.Name, b.AltTitles, b.Links);
            if (MangaContext.MatchSeries(fa, fb) != MangaContext.SeriesMatch.None)
            {
                HashSet<string> linksA = a.Links.Where(MangaContext.IsSeriesLink).Select(MangaContext.NormalizeLink).ToHashSet();
                if (b.Links.FirstOrDefault(l => MangaContext.IsSeriesLink(l) && linksA.Contains(MangaContext.NormalizeLink(l))) is { } shared)
                    reasons.Add($"Same link: {shared}");
                string na = MangaContext.NormalizeTitle(a.Name), nb = MangaContext.NormalizeTitle(b.Name);
                if (na.Length > 0 && na == nb)
                    reasons.Add("Same name");
                else if (a.AltTitles.Any(t => MangaContext.NormalizeTitle(t) == nb))
                    reasons.Add($"\"{a.Name}\" lists \"{b.Name}\" as an alternative title");
                else if (b.AltTitles.Any(t => MangaContext.NormalizeTitle(t) == na))
                    reasons.Add($"\"{b.Name}\" lists \"{a.Name}\" as an alternative title");
            }
        }
        if (differentPageSameSite && reasons.Count > 0)
            reasons.Add("Note: they are different pages on the same website");
        return reasons;
    }

    /// <summary>Groups pairs into sets of series that all look like the same one</summary>
    public static List<List<string>> Group(IEnumerable<Pair> pairs)
    {
        Dictionary<string, string> parent = new();
        string Find(string k)
        {
            while (parent.TryGetValue(k, out string? p) && p != k)
                k = parent[k] = parent.TryGetValue(p, out string? gp) ? gp : p;
            return k;
        }
        foreach (Pair p in pairs)
        {
            parent.TryAdd(p.A, p.A);
            parent.TryAdd(p.B, p.B);
            string ra = Find(p.A), rb = Find(p.B);
            if (ra != rb)
                parent[rb] = ra;
        }
        return parent.Keys.GroupBy(Find).Select(g => g.ToList()).ToList();
    }

    // "Not duplicates" marked by the user
    private static readonly ILog Log = LogManager.GetLogger(typeof(DuplicateFinder));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "duplicates-ignored.json");

    public static string IgnoreKey(string a, string b) => string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";

    public static HashSet<string> Ignored()
    {
        lock (FileLock)
        {
            try
            {
                return File.Exists(FilePath) ? JsonConvert.DeserializeObject<HashSet<string>>(File.ReadAllText(FilePath)) ?? [] : [];
            }
            catch (Exception e)
            {
                Log.Warn($"Couldn't read {FilePath}: {e.Message}");
                return [];
            }
        }
    }

    public static void Ignore(IEnumerable<string> mangaIds)
    {
        string[] ids = mangaIds.Distinct().ToArray();
        lock (FileLock)
        {
            HashSet<string> ignored;
            try
            {
                ignored = File.Exists(FilePath) ? JsonConvert.DeserializeObject<HashSet<string>>(File.ReadAllText(FilePath)) ?? [] : [];
            }
            catch
            {
                ignored = [];
            }
            for (int i = 0; i < ids.Length; i++)
                for (int j = i + 1; j < ids.Length; j++)
                    ignored.Add(IgnoreKey(ids[i], ids[j]));
            File.WriteAllText(FilePath, JsonConvert.SerializeObject(ignored));
        }
    }
}
