using System.Globalization;
using System.Text.RegularExpressions;
using log4net;
using Newtonsoft.Json;

namespace API.Downloads;

/// <summary>
/// Series whose translation has probably been dropped: Japan (the original) is well ahead of the translation, and no
/// group has released a translated chapter for months. The facts are gathered by CheckTranslationsWorker (from
/// MangaUpdates and Tranga's own chapters); whether that counts as "dropped" is worked out from them with the current
/// settings (<see cref="Assess"/>), so changing the settings applies straight away. Kept in translation-watch.json.
/// </summary>
public static class TranslationWatch
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(TranslationWatch));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "translation-watch.json");

    public class Settings
    {
        /// <summary>Check series automatically</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>No translated chapter for this many months…</summary>
        public int MonthsWithoutRelease { get; set; } = 3;
        /// <summary>…while Japan is at least this many chapters ahead</summary>
        public int ChapterGap { get; set; } = 10;
    }

    /// <summary>What was found about one series at its last check</summary>
    public class Entry
    {
        public DateTime CheckedUtc { get; set; }
        public string? MangaUpdatesUrl { get; set; }
        /// <summary>MangaUpdates' "status in country of origin", e.g. "80 Volumes (Ongoing)"</summary>
        public string? OriginalStatus { get; set; }
        /// <summary>ongoing, complete, hiatus, cancelled or null (unknown)</summary>
        public string? OriginalState { get; set; }
        public int? OriginalVolumes { get; set; }
        /// <summary>Chapters out in Japan, when known exactly (MangaUpdates or AniList)</summary>
        public double? OriginalChapters { get; set; }
        /// <summary>Highest chapter on the series' websites in Tranga</summary>
        public double? TrangaChapter { get; set; }
        /// <summary>Highest chapter translated anywhere (MangaUpdates)</summary>
        public double? TranslatedElsewhereChapter { get; set; }
        /// <summary>Chapters per volume, worked out from chapters with a volume number</summary>
        public double? ChaptersPerVolume { get; set; }
        /// <summary>Newest translated release anywhere (MangaUpdates) or new chapter found by Tranga</summary>
        public DateTime? LastTranslationUtc { get; set; }
        public string? LastTranslationBy { get; set; }
        /// <summary>When the series first looked dropped (for "since"); cleared when it doesn't any more</summary>
        public DateTime? DroppedSinceUtc { get; set; }
        /// <summary>The user hid the warning (it shows again if the series stops looking dropped and later does again)</summary>
        public bool Dismissed { get; set; }
        /// <summary>Other websites that have the series (see <see cref="ElsewhereFinder"/>)</summary>
        public List<ElsewhereFinder.Alternative>? Alternatives { get; set; }
        public DateTime? AlternativesCheckedUtc { get; set; }
    }

    public enum Verdict { None, Behind, Dropped }

    /// <param name="Verdict">Dropped: probably dropped by translators. Behind: newer chapters are translated somewhere
    /// Tranga doesn't download from.</param>
    /// <param name="OriginalChapters">Chapters out in Japan (exact or estimated)</param>
    /// <param name="OriginalChaptersEstimated">Estimated from the number of volumes</param>
    /// <param name="TranslatedChapter">Highest translated chapter (anywhere)</param>
    /// <param name="Gap">How many chapters Japan is ahead</param>
    /// <param name="MonthsSinceTranslation">Months since the newest translated chapter</param>
    /// <param name="Reason">Plain-language explanation</param>
    public record Assessment(Verdict Verdict, double? OriginalChapters, bool OriginalChaptersEstimated, double? TranslatedChapter,
        double? Gap, double? MonthsSinceTranslation, string Reason);

    private const double DaysPerMonth = 30.44;

    /// <summary>Whether a series looks dropped, from what was found about it and the current settings</summary>
    public static Assessment Assess(Entry e, Settings s, DateTime nowUtc)
    {
        double? translated = Max(e.TrangaChapter, e.TranslatedElsewhereChapter);
        double? original = e.OriginalChapters;
        bool estimated = false;
        if (original is null && e.OriginalVolumes is > 0 && e.ChaptersPerVolume is > 0)
        {
            // Japan's volumes lag its chapters, so this is a lower estimate: it errs on the side of "not dropped"
            original = Math.Floor(e.OriginalVolumes.Value * e.ChaptersPerVolume.Value);
            estimated = true;
        }
        double? gap = original is not null && translated is not null ? original - translated : null;
        double? months = e.LastTranslationUtc is { } last ? Math.Max(0, (nowUtc - last).TotalDays / DaysPerMonth) : null;
        string since = months is { } m ? MonthsText(m) : "";

        Assessment Result(Verdict v, string reason) => new(v, original, estimated, translated, gap, months, reason);

        if (e.OriginalState == "hiatus")
            return Result(Verdict.None, "The series is on hiatus in Japan, so a pause in translations is expected.");
        if (gap is <= 0 && e.OriginalState == "complete")
            return Result(Verdict.None, "The translation has caught up with the finished series.");

        if (months is { } mo && mo >= s.MonthsWithoutRelease)
        {
            if (gap is { } g && g >= s.ChapterGap)
                return Result(Verdict.Dropped,
                    $"Japan is {(estimated ? "about " : "")}{Num(g)} chapters ahead, and no translated chapter has come out for {since}.");
            // Without a chapter count: a series still running in Japan with no translation for twice as long
            if (gap is null && e.OriginalState == "ongoing" && mo >= 2 * s.MonthsWithoutRelease)
                return Result(Verdict.Dropped,
                    $"The series is still running in Japan, but no translated chapter has come out for {since}.");
        }

        // Translated further somewhere else, recently: the websites in Tranga are behind
        if (e.TranslatedElsewhereChapter is { } elsewhere && e.TrangaChapter is { } here && elsewhere - here >= 3
            && months is { } recent && recent < s.MonthsWithoutRelease)
            return Result(Verdict.Behind,
                $"Chapters up to {Num(elsewhere)} are translated{(e.LastTranslationBy is { } by ? $" (by {by})" : "")}, " +
                $"but your websites only have up to {Num(here)}. Try adding the series from another website.");

        return Result(Verdict.None, gap is { } gg
            ? gg > 0 ? $"Japan is {(estimated ? "about " : "")}{Num(gg)} chapters ahead; translations are still coming out." : "The translation is up to date."
            : "Not enough information to compare with Japan.");
    }

    private static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    private static string Num(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
    private static string MonthsText(double months) => months < 1.5 ? "about a month"
        : months < 18 ? $"{Math.Round(months)} months"
        : $"{Num(Math.Round(months / 12, 1))} years";

    private static readonly Regex CountRex = new(@"(\d+)\s*(volumes?|vols?\b|chapters?|chs?\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Reads MangaUpdates' status text ("116 Volumes (Ongoing)", "120 Chapters (Complete)", "3 Volumes (Hiatus)\n+ extra")
    /// </summary>
    public static (int? Volumes, int? Chapters, string? State) ParseOriginalStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return (null, null, null);
        string firstLine = status.Trim().Split('\n')[0];
        int? volumes = null, chapters = null;
        foreach (Match m in CountRex.Matches(firstLine))
        {
            int n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            if (m.Groups[2].Value.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                volumes ??= n;
            else
                chapters ??= n;
        }
        string lower = status.ToLowerInvariant();
        // "14 Volumes (Complete) + 5 Chapters (Ongoing)" is still running, so ongoing wins over complete
        string? state = lower.Contains("hiatus") ? "hiatus"
            : Regex.IsMatch(lower, @"ongoing|serializ|publishing") ? "ongoing"
            : Regex.IsMatch(lower, @"cancel|discontinu|axed|dropped") ? "cancelled"
            : Regex.IsMatch(lower, @"complete|finished|ended") ? "complete"
            : null;
        return (volumes, chapters, state);
    }

    /// <summary>Chapters per volume from (chapter number, volume number) pairs; null if there's too little to go on</summary>
    public static double? ChaptersPerVolume(IEnumerable<(double Chapter, int Volume)> chapters)
    {
        List<(double Chapter, int Volume)> withVolume = chapters.Where(c => c.Volume >= 2 && c.Chapter > 0).ToList();
        if (withVolume.Count == 0)
            return null;
        int topVolume = withVolume.Max(c => c.Volume);
        double lastChapter = withVolume.Where(c => c.Volume == topVolume).Max(c => c.Chapter);
        return lastChapter / topVolume;
    }

    private static Settings? _settings;
    private static Dictionary<string, Entry>? _entries;

    private class FileData
    {
        public Settings Settings { get; set; } = new();
        public Dictionary<string, Entry> Series { get; set; } = new();
    }

    /// <summary>Call with FileLock held</summary>
    private static void Load()
    {
        if (_entries is not null)
            return;
        try
        {
            if (File.Exists(FilePath) && JsonConvert.DeserializeObject<FileData>(File.ReadAllText(FilePath)) is { } data)
            {
                _settings = data.Settings;
                _entries = data.Series;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't read {FilePath}: {e.Message}");
        }
        _settings ??= new Settings();
        _entries ??= new Dictionary<string, Entry>();
    }

    private static void Save()
    {
        try
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(new FileData { Settings = _settings!, Series = _entries! }, Formatting.Indented));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't save {FilePath}: {e.Message}");
        }
    }

    public static Settings GetSettings()
    {
        lock (FileLock)
        {
            Load();
            return new Settings { Enabled = _settings!.Enabled, MonthsWithoutRelease = _settings.MonthsWithoutRelease, ChapterGap = _settings.ChapterGap };
        }
    }

    public static Settings UpdateSettings(bool? enabled, int? months, int? gap)
    {
        lock (FileLock)
        {
            Load();
            if (enabled is { } en)
                _settings!.Enabled = en;
            if (months is { } mo)
                _settings!.MonthsWithoutRelease = Math.Clamp(mo, 1, 60);
            if (gap is { } g)
                _settings!.ChapterGap = Math.Clamp(g, 1, 1000);
            Save();
        }
        return GetSettings();
    }

    private static Entry Copy(Entry e) => JsonConvert.DeserializeObject<Entry>(JsonConvert.SerializeObject(e))!;

    public static Dictionary<string, Entry> All()
    {
        lock (FileLock)
        {
            Load();
            return _entries!.ToDictionary(kv => kv.Key, kv => Copy(kv.Value));
        }
    }

    public static Entry? Get(string mangaId)
    {
        lock (FileLock)
        {
            Load();
            return _entries!.TryGetValue(mangaId, out Entry? e) ? Copy(e) : null;
        }
    }

    /// <summary>Stores a check's findings. True when the series now looks dropped and didn't before (worth a notification).</summary>
    public static bool Store(string mangaId, Entry found)
    {
        lock (FileLock)
        {
            Load();
            _entries!.TryGetValue(mangaId, out Entry? previous);
            bool dropped = Assess(found, _settings!, DateTime.UtcNow).Verdict == Verdict.Dropped;
            bool wasDropped = previous?.DroppedSinceUtc is not null;
            found.DroppedSinceUtc = dropped ? previous?.DroppedSinceUtc ?? DateTime.UtcNow : null;
            found.Dismissed = dropped && wasDropped && previous!.Dismissed;
            found.Alternatives = previous?.Alternatives;
            found.AlternativesCheckedUtc = previous?.AlternativesCheckedUtc;
            _entries[mangaId] = found;
            Save();
            return dropped && !wasDropped;
        }
    }

    /// <summary>Stores the websites found to have the series (creates the entry if the series wasn't checked yet)</summary>
    public static void SetAlternatives(string mangaId, List<ElsewhereFinder.Alternative> alternatives)
    {
        lock (FileLock)
        {
            Load();
            if (!_entries!.TryGetValue(mangaId, out Entry? e))
                e = _entries[mangaId] = new Entry { CheckedUtc = DateTime.MinValue };
            e.Alternatives = alternatives;
            e.AlternativesCheckedUtc = DateTime.UtcNow;
            Save();
        }
    }

    /// <summary>Forgets a found website (once it's been added to the series)</summary>
    public static void RemoveAlternative(string mangaId, string website)
    {
        lock (FileLock)
        {
            Load();
            if (_entries!.TryGetValue(mangaId, out Entry? e) && e.Alternatives?.RemoveAll(a => a.Website == website) > 0)
                Save();
        }
    }

    public static bool Dismiss(string mangaId)
    {
        lock (FileLock)
        {
            Load();
            if (!_entries!.TryGetValue(mangaId, out Entry? e))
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
            Load();
            HashSet<string> keep = existingMangaIds.ToHashSet();
            List<string> gone = _entries!.Keys.Where(k => !keep.Contains(k)).ToList();
            if (gone.Count == 0)
                return;
            foreach (string k in gone)
                _entries.Remove(k);
            Save();
        }
    }
}
