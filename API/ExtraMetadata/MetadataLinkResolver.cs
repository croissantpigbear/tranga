using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using API.Schema.MangaContext;
using Newtonsoft.Json.Linq;

namespace API.ExtraMetadata;

/// <summary>
/// Turns a link to a series on MangaUpdates, AniList or MyAnimeList into its titles, so the websites can be searched
/// for it ("add by metadata link")
/// </summary>
public static class MetadataLinkResolver
{
    /// <param name="Source">MangaUpdates, AniList or MyAnimeList</param>
    /// <param name="Title">The title to search for first (usually the romanised one websites use)</param>
    /// <param name="OtherTitles">Other titles to try (English, native, alternatives)</param>
    public record Resolved(string Source, string Title, List<string> OtherTitles);

    private static readonly Regex AniListRex = new(@"anilist\.co/manga/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MalRex = new(@"myanimelist\.net/manga/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Tranga/2 (self-hosted)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>Which site a link is for (null: not one of these)</summary>
    public static string? SourceOf(string url) =>
        url.Contains("mangaupdates.com", StringComparison.OrdinalIgnoreCase) ? "MangaUpdates"
        : AniListRex.IsMatch(url) ? "AniList"
        : MalRex.IsMatch(url) ? "MyAnimeList"
        : null;

    /// <summary>The titles behind a link, or null if the series wasn't found</summary>
    /// <exception cref="ExtraMetadataFetcher.SourceUnavailableException">The site couldn't be reached</exception>
    public static async Task<Resolved?> Resolve(string url, CancellationToken ct)
    {
        switch (SourceOf(url))
        {
            case "MangaUpdates":
            {
                if (ExtraMetadataFetcher.MangaUpdatesIdFromLinks([new Link("MangaUpdates", url)]) is not { } id
                    || await ExtraMetadataFetcher.MangaUpdates(HttpMethod.Get, $"series/{id}", null, ct) is not JObject s)
                    return null;
                string? title = Decode(s["title"]?.Value<string>());
                List<string> others = (s["associated"] as JArray ?? new JArray()).Select(a => Decode(a["title"]?.Value<string>())).OfType<string>().ToList();
                return Make("MangaUpdates", title, others);
            }
            case "AniList":
            {
                long id = long.Parse(AniListRex.Match(url).Groups[1].Value);
                const string query = "query($id:Int){Media(id:$id,type:MANGA){title{romaji english native} synonyms}}";
                if (await ExtraMetadataFetcher.AniList(query, new { id }, ct) is not { } r || r["data"]?["Media"] is not JObject m)
                    return null;
                return Make("AniList", m["title"]?["romaji"]?.Value<string>(),
                    new[] { m["title"]?["english"]?.Value<string>(), m["title"]?["native"]?.Value<string>() }
                        .Concat((m["synonyms"] as JArray ?? new JArray()).Select(x => x.Value<string>())).OfType<string>().ToList());
            }
            case "MyAnimeList":
            {
                string id = MalRex.Match(url).Groups[1].Value;
                string baseUrl = Constants.JikanBaseUrl.EndsWith('/') ? Constants.JikanBaseUrl : Constants.JikanBaseUrl + "/";
                HttpResponseMessage response;
                try
                {
                    response = await Http.GetAsync($"{baseUrl}manga/{id}", ct);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    throw new ExtraMetadataFetcher.SourceUnavailableException($"MyAnimeList: {e.Message}");
                }
                using (response)
                {
                    if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                        throw new ExtraMetadataFetcher.SourceUnavailableException($"MyAnimeList: HTTP {(int)response.StatusCode}");
                    if (!response.IsSuccessStatusCode || JObject.Parse(await response.Content.ReadAsStringAsync(ct))["data"] is not JObject d)
                        return null;
                    return Make("MyAnimeList", d["title"]?.Value<string>(),
                        new[] { d["title_english"]?.Value<string>(), d["title_japanese"]?.Value<string>() }
                            .Concat((d["titles"] as JArray ?? new JArray()).Select(t => t["title"]?.Value<string>())).OfType<string>().ToList());
                }
            }
            default:
                return null;
        }
    }

    private static string? Decode(string? s) => s is null ? null : System.Net.WebUtility.HtmlDecode(s);

    private static Resolved? Make(string source, string? title, List<string> others)
    {
        List<string> all = others.Prepend(title ?? "").Select(t => t.Trim()).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all.Count == 0 ? null : new Resolved(source, all[0], all.Skip(1).Take(15).ToList());
    }
}
