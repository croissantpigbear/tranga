using Newtonsoft.Json.Linq;

namespace API.Schema.LibraryContext.LibraryConnectors;

public sealed class Komga(string baseUrl, string auth) : LibraryConnector(LibraryType.Komga, baseUrl, auth)
{
    private readonly HttpClient _httpClient = new ()
    {
        DefaultRequestHeaders =
        {
            { "X-API-Key", auth }
        }
    };
    
    public override async Task UpdateLibrary(CancellationToken ct)
    {
        Log.Debug("Updating Libraries...");
        List<string> libraryIds = await GetLibraryIds(ct);
        foreach (string libraryId in libraryIds)
        {
            if (await _httpClient.PostAsync(BuildUri($"api/v1/libraries/{libraryId}/scan"), null, ct) is { IsSuccessStatusCode: false } res)
            {
                Log.ErrorFormat("Unable to update library {0}: {1} {3} {2}", libraryId, res.StatusCode, res.Content.ReadAsStringAsync(ct), res.RequestMessage?.RequestUri);
            }
        }
    }

    /// <summary>
    /// Fetches all libraries available to the user
    /// </summary>
    /// <returns>Array of KomgaLibraries</returns>
    private async Task<List<string>> GetLibraryIds(CancellationToken ct)
    {
        Log.Debug("Getting Libraries...");
        if (await _httpClient.GetStringAsync(BuildUri("api/v1/libraries"), ct) is not { } responseData)
        {
            Log.Error("Unable to fetch libraries");
            return [];
        }

        // The response is an array of libraries: "[*].id" (a plain "id" matches nothing on an array, so no scan ever ran)
        JArray librariesJson = JArray.Parse(responseData);
        return librariesJson.SelectTokens("[*].id").Values<string>().OfType<string>().ToList();
    }

    /// <summary>A series in Komga</summary>
    internal record KomgaSeries(string Id, string Name);

    /// <summary>
    /// Finds the Komga series with one of these titles (Komga's search, matched by name ignoring case, accents and
    /// punctuation), or null
    /// </summary>
    internal async Task<KomgaSeries?> FindSeries(IEnumerable<string> titles, CancellationToken ct)
    {
        string[] all = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToArray();
        HashSet<string> wanted = all.Select(Kavita.NormalizeTitle).Where(t => t.Length > 0).ToHashSet();
        if (wanted.Count == 0)
            return null;
        foreach (string query in all.Take(3))
        {
            HttpResponseMessage response = await _httpClient.GetAsync(BuildUri($"api/v1/series?search={Uri.EscapeDataString(query)}&size=20"), ct);
            if (!response.IsSuccessStatusCode)
            {
                Log.Debug($"Komga search for \"{query}\" failed: {(int)response.StatusCode}");
                continue;
            }
            JObject result = JObject.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (JToken series in result["content"] as JArray ?? new JArray())
            {
                string? id = series["id"]?.Value<string>();
                string[] names = new[] { series["name"]?.Value<string>(), series["metadata"]?["title"]?.Value<string>() }
                    .OfType<string>().ToArray();
                if (id is not null && names.Any(n => wanted.Contains(Kavita.NormalizeTitle(n))))
                    return new KomgaSeries(id, names[0]);
            }
        }
        return null;
    }

    internal override async Task<bool> Test(CancellationToken ct)
    {
        Log.Debug("Testing...");
        if (await _httpClient.GetAsync(BuildUri("api/v2/users/me"), ct) is { IsSuccessStatusCode: false } res)
        {
            Log.ErrorFormat("Unable to fetch account: {0} {2} {1}", res.StatusCode, await res.Content.ReadAsStringAsync(ct), res.RequestMessage?.RequestUri);
            return false;
        }

        return true;
    }
}