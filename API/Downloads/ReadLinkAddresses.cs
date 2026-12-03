using log4net;
using Newtonsoft.Json;

namespace API.Downloads;

/// <summary>
/// The address to use in links to a reading server (Kavita / Komga), when the address Tranga uses to reach it isn't one a
/// browser can open (e.g. "http://kavita:5000" inside Docker). Kept in read-links.json, by LibraryConnector key.
/// </summary>
public static class ReadLinkAddresses
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ReadLinkAddresses));
    private static readonly Lock FileLock = new();
    private static string FilePath => Path.Join(TrangaSettings.WorkingDirectory, "read-links.json");
    private static Dictionary<string, string>? _data;

    /// <summary>Call with FileLock held</summary>
    private static Dictionary<string, string> Data()
    {
        if (_data is not null)
            return _data;
        try
        {
            if (File.Exists(FilePath))
                _data = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(FilePath));
        }
        catch (Exception e)
        {
            Log.Warn($"Couldn't read {FilePath}: {e.Message}");
        }
        return _data ??= new Dictionary<string, string>();
    }

    public static Dictionary<string, string> All()
    {
        lock (FileLock)
            return new Dictionary<string, string>(Data());
    }

    public static string? Get(string connectorKey)
    {
        lock (FileLock)
            return Data().TryGetValue(connectorKey, out string? url) ? url : null;
    }

    /// <summary>An absolute http(s) address without a trailing slash, or null if it isn't one</summary>
    public static string? Normalize(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.ToString().TrimEnd('/')
            : null;

    /// <summary>Sets (or with null/empty, removes) the link address of a reading server</summary>
    public static void Set(string connectorKey, string? url)
    {
        lock (FileLock)
        {
            Dictionary<string, string> d = Data();
            if (Normalize(url) is { } clean)
                d[connectorKey] = clean;
            else
                d.Remove(connectorKey);
            try
            {
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(d, Formatting.Indented));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception e)
            {
                Log.Warn($"Couldn't save {FilePath}: {e.Message}");
            }
        }
    }
}
