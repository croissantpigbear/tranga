using log4net;
using Newtonsoft.Json;

namespace API.Scheduling;

/// <summary>
/// When each scheduled job last finished, kept across restarts (last-runs.json next to settings.json), so a restart
/// doesn't run every job again: a job only runs at startup if it's due.
/// </summary>
public static class LastRuns
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(LastRuns));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "last-runs.json");
    private static Dictionary<string, DateTime>? _data;

    /// <summary>Jobs that run more often than this run at startup anyway; not worth writing down</summary>
    private static readonly TimeSpan RememberFrom = TimeSpan.FromMinutes(30);

    /// <summary>Call with FileLock held</summary>
    private static Dictionary<string, DateTime> Data()
    {
        if (_data is not null)
            return _data;
        try
        {
            if (File.Exists(FilePath))
                _data = JsonConvert.DeserializeObject<Dictionary<string, DateTime>>(File.ReadAllText(FilePath));
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't read {FilePath}: {e.Message}");
        }
        return _data ??= new Dictionary<string, DateTime>();
    }

    private static string Name(object job) => job.GetType().Name;

    /// <summary>When the job last finished (before this start, too), or null</summary>
    public static DateTime? Get(object job)
    {
        lock (FileLock)
            return Data().TryGetValue(Name(job), out DateTime at) ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
    }

    /// <summary>Notes that the job finished now</summary>
    public static void Record(object job, TimeSpan interval, DateTime finishedUtc)
    {
        if (interval < RememberFrom)
            return;
        lock (FileLock)
        {
            Data()[Name(job)] = finishedUtc;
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
    }
}
