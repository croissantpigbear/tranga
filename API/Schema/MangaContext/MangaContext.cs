using API.MangaConnectors;
using API.Schema.MangaContext.MetadataFetchers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace API.Schema.MangaContext;

public class MangaContext(DbContextOptions<MangaContext> options) : TrangaBaseContext<MangaContext>(options)
{
    public DbSet<Manga> Mangas { get; set; }
    public DbSet<FileLibrary> FileLibraries { get; set; }
    public DbSet<Chapter> Chapters { get; set; }
    public DbSet<Author> Authors { get; set; }
    public DbSet<MangaTag> Tags { get; set; }
    public DbSet<MangaConnectorId<Manga>> MangaConnectorToManga { get; set; }
    public DbSet<MangaConnectorId<Chapter>> MangaConnectorToChapter { get; set; }
    public DbSet<MetadataEntry> MetadataEntries { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        //MangaConnector Types
        modelBuilder.Entity<MangaConnector>()
            .HasDiscriminator(c => c.Name)
            .HasValue<Global>("Global")
            .HasValue<AsuraComic>("AsuraComic")
            .HasValue<MangaDex>("MangaDex")
            .HasValue<Mangaworld>("Mangaworld")
            .HasValue<WeebCentral>("WeebCentral");

        //Manga has many Chapters
        modelBuilder.Entity<Manga>()
            .HasMany<Chapter>(m => m.Chapters)
            .WithOne(c => c.ParentManga)
            .HasForeignKey(c => c.ParentMangaId)
            .OnDelete(DeleteBehavior.Cascade);
        //Chapter has MangaConnectorIds
        modelBuilder.Entity<Chapter>()
            .HasMany<MangaConnectorId<Chapter>>(c => c.MangaConnectorIds)
            .WithOne(id => id.Obj)
            .HasForeignKey(id => id.ObjId)
            .OnDelete(DeleteBehavior.Cascade);
        //Manga owns MangaAltTitles
        modelBuilder.Entity<Manga>()
            .OwnsMany<AltTitle>(m => m.AltTitles)
            .WithOwner();
        modelBuilder.Entity<Manga>()
            .Navigation(m => m.AltTitles)
            .AutoInclude();
        //Manga owns Links
        modelBuilder.Entity<Manga>()
            .OwnsMany<Link>(m => m.Links)
            .WithOwner();
        modelBuilder.Entity<Manga>()
            .Navigation(m => m.Links)
            .AutoInclude();
        //Manga has many Tags associated with many Obj
        modelBuilder.Entity<Manga>()
            .HasMany<MangaTag>(m => m.MangaTags)
            .WithMany()
            .UsingEntity("MangaTagToManga",
                l => l.HasOne(typeof(MangaTag)).WithMany().HasForeignKey("MangaTagIds")
                    .HasPrincipalKey(nameof(MangaTag.Tag)),
                r => r.HasOne(typeof(Manga)).WithMany().HasForeignKey("MangaIds").HasPrincipalKey(nameof(Manga.Key)),
                j => j.HasKey("MangaTagIds", "MangaIds")
            );
        modelBuilder.Entity<Manga>()
            .Navigation(m => m.MangaTags)
            .AutoInclude();
        //Manga has many Authors associated with many Obj
        modelBuilder.Entity<Manga>()
            .HasMany<Author>(m => m.Authors)
            .WithMany()
            .UsingEntity("AuthorToManga",
                l => l.HasOne(typeof(Author)).WithMany().HasForeignKey("AuthorIds").HasPrincipalKey(nameof(Author.Key)),
                r => r.HasOne(typeof(Manga)).WithMany().HasForeignKey("MangaIds").HasPrincipalKey(nameof(Manga.Key)),
                j => j.HasKey("AuthorIds", "MangaIds")
            );
        modelBuilder.Entity<Manga>()
            .Navigation(m => m.Authors)
            .AutoInclude();
        //Manga has many MangaIds
        modelBuilder.Entity<Manga>()
            .HasMany<MangaConnectorId<Manga>>(m => m.MangaConnectorIds)
            .WithOne(id => id.Obj)
            .HasForeignKey(id => id.ObjId)
            .OnDelete(DeleteBehavior.Cascade);


        //FileLibrary has many Mangas
        modelBuilder.Entity<FileLibrary>()
            .HasMany<Manga>()
            .WithOne(m => m.Library)
            .HasForeignKey(m => m.LibraryId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<MetadataFetcher>()
            .HasDiscriminator<string>(nameof(MetadataEntry))
            .HasValue<MyAnimeList>(nameof(MyAnimeList));
        //MetadataEntry
        modelBuilder.Entity<MetadataEntry>()
            .HasOne<Manga>(entry => entry.Manga)
            .WithMany()
            .OnDelete(DeleteBehavior.Cascade);
    }

    /// <summary>
    /// Finds a Manga already in the database that is the same series as <paramref name="other"/> (see
    /// <see cref="SameSeries"/>). The same page on the same website is always the same series; a different page on the
    /// same website is always a different one (e.g. a series and its separate "[R18]" version).
    /// </summary>
    /// <param name="other">Manga being added</param>
    /// <param name="otherId">Its page on the website it was found on, if known</param>
    /// <param name="ct"></param>
    public async Task<string?> FindMangaLike(Manga other, CancellationToken ct, MangaConnectorId<Manga>? otherId = null)
    {
        var mangas = await MangaWithMetadata().Select(m => new
        {
            Id = m.Key,
            m.Name,
            AltTitles = m.AltTitles.Select(a => a.Title).ToList(),
            Links = m.Links.Select(l => l.LinkUrl).ToList(),
            Pages = m.MangaConnectorIds.Select(id => new { id.MangaConnectorName, id.IdOnConnectorSite }).ToList()
        }).ToListAsync(ct);

        // The same page on the same website is always the same series
        if (otherId is not null && mangas.FirstOrDefault(m => m.Pages.Any(p => p.MangaConnectorName == otherId.MangaConnectorName
                                                                             && p.IdOnConnectorSite == otherId.IdOnConnectorSite)) is { } samePage)
            return samePage.Id;

        SeriesFacts adding = new(other.Key, other.Name, other.AltTitles.Select(a => a.Title).ToList(), other.Links.Select(l => l.LinkUrl).ToList());
        string? byAltTitle = null;
        foreach (var m in mangas)
        {
            // A different page on the same website is a different series
            if (otherId is not null && m.Pages.Any(p => p.MangaConnectorName == otherId.MangaConnectorName
                                                       && p.IdOnConnectorSite != otherId.IdOnConnectorSite))
                continue;
            switch (MatchSeries(new SeriesFacts(m.Id, m.Name, m.AltTitles, m.Links), adding))
            {
                case SeriesMatch.NameOrLink:
                    return m.Id;
                case SeriesMatch.AltTitle:
                    byAltTitle ??= m.Id; // a series with exactly this name or a shared link wins
                    break;
            }
        }
        return byAltTitle;
    }

    /// <summary>What <see cref="SameSeries"/> compares: a series' key, name, alternative titles and link URLs</summary>
    internal record SeriesFacts(string Key, string Name, IReadOnlyCollection<string> AltTitles, IReadOnlyCollection<string> Links);

    /// <summary>
    /// Sites that file a whole franchise (main story, sequels, side stories) under one entry. MangaDex gives every part
    /// the same AniList/MyAnimeList/Kitsu/Anime-Planet link, so sharing one of these proves nothing.
    /// </summary>
    private static readonly string[] FranchiseLinkHosts = ["anilist.co", "myanimelist.net", "kitsu.io", "kitsu.app", "anime-planet.com"];

    private static string? LinkHost(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.Host.ToLowerInvariant().Replace("www.", "") : null;

    internal static string NormalizeLink(string url) => url.Trim().TrimEnd('/').ToLowerInvariant().Replace("://www.", "://");

    /// <summary>A link that identifies one series: a web address (MangaDex stores e.g. Kitsu as a bare number), not on a franchise-wide site</summary>
    internal static bool IsSeriesLink(string url) => LinkHost(url) is { Length: > 0 } host
        && !FranchiseLinkHosts.Any(h => host == h || host.EndsWith("." + h));

    /// <summary>New-style MangaUpdates ids (base-36, e.g. "j0k7owk") in the links. Every part of a franchise has its own.</summary>
    internal static HashSet<string> MangaUpdatesIds(IEnumerable<string> links) => links
        .Where(l => LinkHost(l) is { } host && host.EndsWith("mangaupdates.com"))
        .Select(l => System.Text.RegularExpressions.Regex.Match(l, @"(?:[?&]id=|/series/)([0-9a-z]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        .Where(m => m.Success)
        .Select(m => m.Groups[1].Value.ToLowerInvariant())
        .Where(id => id.Any(char.IsAsciiLetter)) // old numeric ids use a different numbering
        .ToHashSet();

    /// <summary>A title reduced to its letters and digits, lower case: "Gacha Gacha ~Secret~" → "gachagachasecret"</summary>
    internal static string NormalizeTitle(string title) =>
        new(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>
    /// Whether two series are the same, from their names, alternative titles and links:
    /// <list type="bullet">
    /// <item>a shared link counts, except links to sites that group a whole franchise under one entry (AniList,
    /// MyAnimeList, Kitsu, Anime-Planet);</item>
    /// <item>different MangaUpdates entries always mean different series;</item>
    /// <item>names count when they are the same, or when one series lists the other's name as an alternative title.
    /// Two series that merely share an alternative title ("Gacha Gacha") are not the same: sites list the franchise
    /// name and the other parts' names as alternative titles;</item>
    /// <item>"Title" and "Title [R18]" / "Title (Colored)" are different editions, unless they share a link.</item>
    /// </list>
    /// </summary>
    internal static bool SameSeries(SeriesFacts a, SeriesFacts b) => MatchSeries(a, b) != SeriesMatch.None;

    internal enum SeriesMatch { None, AltTitle, NameOrLink }

    /// <summary><see cref="SameSeries"/>, and whether it's only because one lists the other's name as an alternative title</summary>
    internal static SeriesMatch MatchSeries(SeriesFacts a, SeriesFacts b)
    {
        HashSet<string> muA = MangaUpdatesIds(a.Links), muB = MangaUpdatesIds(b.Links);
        if (muA.Count > 0 && muB.Count > 0 && !muA.Overlaps(muB))
            return SeriesMatch.None;

        HashSet<string> linksA = a.Links.Where(IsSeriesLink).Select(NormalizeLink).ToHashSet();
        bool sameLink = muA.Overlaps(muB) // however the MangaUpdates link is written
                        || b.Links.Where(IsSeriesLink).Select(NormalizeLink).Any(linksA.Contains);

        string nameA = NormalizeTitle(a.Name), nameB = NormalizeTitle(b.Name);
        bool sameName = a.Key == b.Key || (nameA.Length > 0 && nameA == nameB);
        bool altTitle = (nameB.Length > 0 && a.AltTitles.Any(t => NormalizeTitle(t) == nameB))
                        || (nameA.Length > 0 && b.AltTitles.Any(t => NormalizeTitle(t) == nameA));
        if (sameLink)
            return SeriesMatch.NameOrLink;
        if (!sameName && !altTitle)
            return SeriesMatch.None;
        // "Title" and "Title [R18]" / "Title (Colored)" are different editions, unless they share a link
        if (!EditionTags(a.Name).SetEquals(EditionTags(b.Name)))
            return SeriesMatch.None;
        return sameName ? SeriesMatch.NameOrLink : SeriesMatch.AltTitle;
    }

    private static readonly System.Text.RegularExpressions.Regex EditionRex = new(
        @"\b(r ?-?18|adult|uncensored|censored|colou?r(?:ed)?|full ?colou?r|official|novel|light ?novel|anthology|one ?-?shot|doujin(shi)?|remake|webtoon|spin ?-?off)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Edition markers in a series name ("R18", "Colored", "Official", …), normalized</summary>
    internal static HashSet<string> EditionTags(string name) => EditionRex.Matches(name)
        .Select(m => new string(m.Value.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray())
            .Replace("colour", "color").Replace("colored", "color").Replace("doujinshi", "doujin"))
        .ToHashSet();

    public IIncludableQueryable<Manga, ICollection<AltTitle>> MangaWithMetadata() =>
        Mangas
            .Include(m => m.Library)
            .Include(m => m.Authors)
            .Include(m => m.MangaTags)
            .Include(m => m.Links)
            .Include(m => m.AltTitles);

    public IIncludableQueryable<Manga, ICollection<MangaConnectorId<Manga>>> MangaIncludeAll() =>
        MangaWithMetadata()
            .Include(m => m.Chapters)
            .Include(m => m.MangaConnectorIds);
}
