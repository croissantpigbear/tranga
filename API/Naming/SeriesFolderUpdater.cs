using API.Schema.MangaContext;
using API.Workers;
using log4net;

namespace API.Naming;

/// <summary>
/// When a series' year is found after it was added (the website had none; MangaUpdates or AniList did), its folder is
/// renamed to what the naming scheme gives now ("Title" → "Title (2019)"), but only if the folder still has the name
/// Tranga gave it: folders renamed by hand, or named by another scheme, are left alone.
/// </summary>
public static class SeriesFolderUpdater
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SeriesFolderUpdater));

    /// <summary>
    /// Updates <see cref="Manga.DirectoryName"/> (save the context afterwards) and returns the job that moves the folder
    /// on disk, if there is one. Needs <see cref="Manga.Library"/> loaded.
    /// </summary>
    public static BaseWorker? AfterYearFound(Manga manga)
    {
        string scheme = SeriesNamingSettings.SeriesFolderScheme;
        string wanted = NamingFormatter.SeriesFolderName(scheme, manga);
        if (wanted == manga.DirectoryName)
            return null;
        // Still the automatic name (also the old "Title ()" for a series without a year)?
        if (manga.DirectoryName.RemoveEmptyBrackets() != NamingFormatter.SeriesFolderName(scheme, manga, withoutYear: true))
            return null;

        if (manga.Library is not { } library)
        {
            manga.SetDirectoryName(wanted);
            return null;
        }
        string oldFolder = Path.Join(library.BasePath, manga.DirectoryName), newFolder = Path.Join(library.BasePath, wanted);
        if (Directory.Exists(newFolder))
        {
            Log.Info($"Not renaming the folder of {manga.Name} to \"{wanted}\": a folder with that name exists.");
            return null;
        }
        manga.SetDirectoryName(wanted);
        if (!Directory.Exists(oldFolder))
            return null;
        Log.Info($"Renaming the folder of {manga.Name} to \"{wanted}\" (year found).");
        return new MoveFileOrFolderWorker(newFolder, oldFolder);
    }

    /// <summary>The year in MangaUpdates' or AniList's details, if it's a plausible one</summary>
    public static uint? YearFrom(API.ExtraMetadata.ExtraMetadataData data)
    {
        int? year = int.TryParse(data.MangaUpdates?.StartYear ?? data.MangaUpdates?.Year, out int y) ? y : data.AniList?.StartYear;
        return year is > 1900 and < 2200 ? (uint)year.Value : null;
    }
}
