using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RaidDesk.GameData;

/// <summary>
/// The drawn maps from tarkov.dev's interactive map (public files, no account): which picture belongs to
/// which map, how game coordinates line up with it, and its floors. Pictures are downloaded once and kept
/// in data\cache\mapart, so a map you've opened before works offline.
/// </summary>
public sealed class MapArtService : IDisposable
{
    private const string MetaUrl = "https://raw.githubusercontent.com/the-hideout/tarkov-dev/main/src/data/maps.json";
    private const string AssetPrefix = "https://assets.tarkov.dev/maps/";
    private static readonly TimeSpan MetaMaxAge = TimeSpan.FromHours(24);

    // RaidDesk's map names (from tarkov.dev's game data) that share a picture with another map.
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["night-factory"] = "factory",
        ["ground-zero-21"] = "ground-zero",
        ["ground-zero-tutorial"] = "ground-zero",
        ["the-lab-dark"] = "the-lab",
    };

    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly ILogger<MapArtService> _log;
    private readonly SemaphoreSlim _metaLock = new(1, 1);
    private JsonArray? _meta;
    private DateTimeOffset _metaAt;
    private DateTimeOffset _lastTry;

    public MapArtService(AppPaths paths, ILogger<MapArtService> log)
    {
        _dir = Path.Combine(paths.CacheDir, "mapart");
        Directory.CreateDirectory(Path.Combine(_dir, "files"));
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RaidDesk", "0.2"));
    }

    /// <summary>
    /// The interactive-map entry for a map, with picture links pointing at RaidDesk's local copy.
    /// Null when tarkov.dev has no drawn map for it (RaidDesk then draws its own outline).
    /// </summary>
    public async Task<JsonObject?> EntryAsync(string normalizedName, CancellationToken ct)
    {
        var meta = await MetaAsync(ct);
        if (meta == null) return null;
        var name = Aliases.GetValueOrDefault(normalizedName, normalizedName);
        var group = meta.OfType<JsonObject>().FirstOrDefault(g => (string?)g["normalizedName"] == name);
        var entry = (group?["maps"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(m => (string?)m["projection"] == "interactive");
        if (entry == null) return null;

        var copy = (JsonObject)entry.DeepClone();
        Localize(copy, "svgPath");
        Localize(copy, "tilePath");
        if (copy["layers"] is JsonArray layers)
        {
            foreach (var layer in layers.OfType<JsonObject>()) Localize(layer, "tilePath");
        }
        return copy;
    }

    private static void Localize(JsonObject o, string key)
    {
        if ((string?)o[key] is { } url && url.StartsWith(AssetPrefix, StringComparison.Ordinal))
        {
            // Tile links keep their {z}/{x}/{y} placeholders; the page fills them in.
            o[key] = "/api/mapfile/" + url[AssetPrefix.Length..];
        }
        else if (o.ContainsKey(key))
        {
            o.Remove(key);
        }
    }

    /// <summary>
    /// A map picture with only some of its floors: tarkov.dev's drawings keep each floor in its own top-level
    /// group (Ground_Level, Second_Floor, ...), so the page can stack the floor you're on over the ground.
    /// </summary>
    public async Task<(byte[] Bytes, string ContentType)?> SvgFloorsAsync(string relative, string groups, CancellationToken ct)
    {
        var key = relative + "|" + groups;
        if (_floorCache.TryGetValue(key, out var hit)) return (hit, "image/svg+xml");
        var file = await FileAsync(relative, ct);
        if (file == null || file.Value.ContentType != "image/svg+xml") return file;

        var keep = groups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null };
        using var reader = System.Xml.XmlReader.Create(new MemoryStream(file.Value.Bytes), settings);
        var doc = System.Xml.Linq.XDocument.Load(reader);
        var top = doc.Root?.Elements().Where(e => e.Name.LocalName == "g" && !keep.Contains((string?)e.Attribute("id") ?? "")).ToList() ?? [];
        foreach (var g in top) g.Remove();
        var bytes = Encoding.UTF8.GetBytes(doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
        if (_floorCache.Count > 64) _floorCache.Clear();
        _floorCache[key] = bytes;
        return (bytes, "image/svg+xml");
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _floorCache = new();

    /// <summary>A map picture or tile, from the local copy or downloaded once. Only tarkov.dev map files are allowed.</summary>
    public async Task<(byte[] Bytes, string ContentType)?> FileAsync(string relative, CancellationToken ct)
    {
        if (relative.Contains("..") || relative.Contains('\\') || relative.Contains(':') || relative.Length > 300) return null;
        var ext = Path.GetExtension(relative).ToLowerInvariant();
        var type = ext switch
        {
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => null,
        };
        if (type == null) return null;

        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(relative)))[..20].ToLowerInvariant();
        var file = Path.Combine(_dir, "files", hash + ext);
        if (File.Exists(file)) return (await File.ReadAllBytesAsync(file, ct), type);

        using var response = await _http.GetAsync(AssetPrefix + relative, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // tiles outside the map don't exist
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var tmp = file + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, file, overwrite: true);
        return (bytes, type);
    }

    private async Task<JsonArray?> MetaAsync(CancellationToken ct)
    {
        if (_meta != null && DateTimeOffset.Now - _metaAt < MetaMaxAge) return _meta;
        if (_meta == null && DateTimeOffset.Now - _lastTry < TimeSpan.FromMinutes(2)) return null; // offline: don't retry on every request
        await _metaLock.WaitAsync(ct);
        try
        {
            if (_meta != null && DateTimeOffset.Now - _metaAt < MetaMaxAge) return _meta;
            _lastTry = DateTimeOffset.Now;
            var cache = Path.Combine(_dir, "maps.json");
            var cacheFresh = File.Exists(cache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < MetaMaxAge;
            if (!cacheFresh)
            {
                try
                {
                    var text = await _http.GetStringAsync(MetaUrl, ct);
                    if (JsonNode.Parse(text) is JsonArray)
                    {
                        await File.WriteAllTextAsync(cache + ".tmp", text, ct);
                        File.Move(cache + ".tmp", cache, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "Couldn't refresh tarkov.dev map list; using the saved copy if there is one");
                }
            }
            if (File.Exists(cache))
            {
                _meta = JsonNode.Parse(await File.ReadAllTextAsync(cache, ct)) as JsonArray;
                _metaAt = DateTimeOffset.Now;
            }
            return _meta;
        }
        finally
        {
            _metaLock.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _metaLock.Dispose();
    }
}
