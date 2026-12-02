using System.Diagnostics.CodeAnalysis;
using API.Downloads;
using API.MangaConnectors;
using API.Schema.MangaContext;
using API.Schema.NotificationsContext;
using Microsoft.EntityFrameworkCore;

namespace API.Workers.PeriodicWorkers;

/// <summary>
/// Once a day (Settings → Schedules): asks MangaDex which series in the library now have an official English release.
/// MangaDex usually removes their fan translations soon after, so the user is told (a notification, and a warning on
/// the series page) while there's still time to add the series from another website.
/// </summary>
public class CheckOfficialReleasesWorker(TimeSpan? interval = null, IEnumerable<BaseWorker>? dependsOn = null)
    : BaseWorkerWithContexts(dependsOn), IPeriodic
{
    public DateTime LastExecution { get; set; } = DateTime.UnixEpoch;
    public TimeSpan Interval { get; set; } = interval ?? TimeSpan.FromDays(1);

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private MangaContext MangaContext = null!;
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    private NotificationsContext NotificationsContext = null!;

    protected override void SetContexts(IServiceScope serviceScope)
    {
        MangaContext = GetContext<MangaContext>(serviceScope);
        NotificationsContext = GetContext<NotificationsContext>(serviceScope);
    }

    protected override async Task<BaseWorker[]> DoWorkInternal()
    {
        if (!Tranga.TryGetMangaConnector("MangaDex", out MangaConnector? connector) || connector is not MangaDex mangaDex
            || !connector.Enabled)
            return [];

        // Series in the library that download from MangaDex
        var series = await MangaContext.MangaConnectorToManga
            .Where(id => id.MangaConnectorName == connector.Name && id.UseForDownload)
            .Select(id => new { MangaId = id.ObjId, id.IdOnConnectorSite, id.Obj.Name })
            .ToListAsync(CancellationToken);
        LicenseWatch.Prune(await MangaContext.Mangas.Select(m => m.Key).ToListAsync(CancellationToken));
        if (series.Count == 0)
            return [];

        Dictionary<string, string>? official = await Task.Run(() =>
            mangaDex.GetOfficialEnglishLinks(series.Select(s => s.IdOnConnectorSite).ToList()), CancellationToken);
        if (official is null)
            return [];

        List<string> newlyLicensed = [];
        foreach (var s in series)
            if (official.TryGetValue(s.IdOnConnectorSite, out string? url) && LicenseWatch.MarkLicensed(s.MangaId, url))
                newlyLicensed.Add(s.Name);
        Log.InfoFormat("Official releases: {0} of {1} MangaDex series have one; {2} new.", official.Count, series.Count, newlyLicensed.Count);
        if (newlyLicensed.Count == 0)
            return [];

        string names = string.Join(", ", newlyLicensed.Take(10)) + (newlyLicensed.Count > 10 ? $" and {newlyLicensed.Count - 10} more" : "");
        string message = $"{names} {(newlyLicensed.Count == 1 ? "now has" : "now have")} an official English release. " +
                         "MangaDex usually removes fan translations after this, so new chapters may stop. " +
                         "Add these series from another website in Tranga to keep them going.";
        await NotificationsContext.Notifications.AddAsync(new Notification(
            newlyLicensed.Count == 1 ? "Officially licensed in English" : $"{newlyLicensed.Count} series officially licensed in English",
            message.Length <= 512 ? message : message[..511] + "…", NotificationUrgency.High), CancellationToken);
        if (await NotificationsContext.Sync(CancellationToken, GetType(), "Official releases") is { success: false } e)
            Log.Error($"Failed to save notification: {e.exceptionMessage}");
        return [];
    }
}
