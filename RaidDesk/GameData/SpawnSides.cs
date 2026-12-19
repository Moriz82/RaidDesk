using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RaidDesk.GameData;

/// <summary>A PMC spawn point and the spawn zone ("side") it belongs to.</summary>
public sealed record SideSpawn(double X, double Y, double Z, string Zone);

/// <summary>An extract and the spawn zones it's open to. <paramref name="Name"/> is the game's internal name.</summary>
public sealed record SideExit(string Name, string Display, string[] Zones);

/// <summary>Which extracts each spawn zone can use on one map.</summary>
public sealed record MapSides(string NameId, SideSpawn[] Spawns, SideExit[] Exits, DateTimeOffset FetchedAt);

/// <summary>
/// Spawn zones and the extracts each one can use, from SPT's copy of the game's location files
/// (github.com/sp-tarkov/server-csharp, public, no account). tarkov.dev doesn't publish this. The copy can lag
/// the live game by a patch, so extracts it doesn't know are reported as unknown, not closed.
/// Kept in data\cache\spt for a week.
/// </summary>
public sealed class SpawnSidesService : IDisposable
{
    private const string Database = "https://raw.githubusercontent.com/sp-tarkov/server-csharp/main/Libraries/SPTarkov.Server.Assets/SPT_Data/database/";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly ILogger<SpawnSidesService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failed = new();

    public SpawnSidesService(AppPaths paths, ILogger<SpawnSidesService> log)
    {
        _dir = Path.Combine(paths.CacheDir, "spt");
        Directory.CreateDirectory(_dir);
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RaidDesk", "0.2"));
    }

    /// <param name="nameId">The game's location id from tarkov.dev ("bigmap", "RezervBase").</param>
    public async Task<MapSides?> ForMapAsync(string nameId, CancellationToken ct)
    {
        var id = nameId.ToLowerInvariant();
        if (id.Length == 0 || id.Any(c => !char.IsLetterOrDigit(c) && c != '_')) return null;
        var file = Path.Combine(_dir, id + ".json");
        var cached = JsonFile.Read<MapSides>(file);
        if (cached != null && DateTimeOffset.Now - cached.FetchedAt < MaxAge) return cached;
        if (_failed.TryGetValue(id, out var failedAt) && DateTimeOffset.Now - failedAt < RetryAfter) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            using var location = await GetJsonAsync($"{Database}locations/{id}/base.json", ct);
            using var names = await LocaleAsync(ct);
            var sides = SpawnSides.Parse(id, location.RootElement, key =>
                names.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null, DateTimeOffset.Now);
            JsonFile.Write(file, sides);
            _failed.TryRemove(id, out _);
            return sides;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogInformation("Spawn sides for {Map} not read: {Error}", id, ex.Message);
            _failed[id] = DateTimeOffset.Now;
            return cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    // The game's English text: turns internal extract names ("EXFIL_ZB013") into what the game shows ("ZB-013").
    private async Task<JsonDocument> LocaleAsync(CancellationToken ct)
    {
        var file = Path.Combine(_dir, "en.json");
        if (!File.Exists(file) || DateTime.Now - File.GetLastWriteTime(file) > MaxAge)
        {
            var bytes = await _http.GetByteArrayAsync($"{Database}locales/global/en.json", ct);
            JsonDocument.Parse(bytes).Dispose(); // only keep it if it's valid
            await File.WriteAllBytesAsync(file, bytes, ct);
        }
        return JsonDocument.Parse(await File.ReadAllBytesAsync(file, ct));
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) =>
        JsonDocument.Parse(await _http.GetByteArrayAsync(url, ct));

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}

public static class SpawnSides
{
    public static MapSides Parse(string nameId, JsonElement location, Func<string, string?> translate, DateTimeOffset at)
    {
        var exits = new List<SideExit>();
        if (location.TryGetProperty("exits", out var ex) && ex.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in ex.EnumerateArray())
            {
                var name = e.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                if (name.Length == 0) continue;
                var zones = (e.TryGetProperty("EntryPoints", out var ep) ? ep.GetString() ?? "" : "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                exits.Add(new SideExit(name, (translate(name) ?? name).Trim(), zones));
            }
        }

        var spawns = new List<SideSpawn>();
        if (location.TryGetProperty("SpawnPointParams", out var sp) && sp.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in sp.EnumerateArray())
            {
                var zone = s.TryGetProperty("Infiltration", out var inf) ? (inf.GetString() ?? "").Trim() : "";
                if (zone.Length == 0) continue;
                var sides = s.TryGetProperty("Sides", out var sd) && sd.ValueKind == JsonValueKind.Array
                    ? sd.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
                if (!sides.Any(x => x.Equals("Pmc", StringComparison.OrdinalIgnoreCase) || x.Equals("All", StringComparison.OrdinalIgnoreCase))) continue;
                if (!s.TryGetProperty("Position", out var p)) continue;
                spawns.Add(new SideSpawn(Num(p, "x"), Num(p, "y"), Num(p, "z"), zone));
            }
        }
        return new MapSides(nameId, [.. spawns], [.. exits], at);
    }

    /// <summary>
    /// For each of tarkov.dev's extract names, the spawn zones that can use it, or null when the game data doesn't
    /// list it (a newer extract, or a name that changed). Exact names first, then one name containing the other.
    /// </summary>
    public static Dictionary<string, string[]?> Match(IEnumerable<string> extractNames, IReadOnlyList<SideExit> exits)
    {
        var names = extractNames.Distinct().ToList();
        var result = names.ToDictionary(n => n, _ => (string[]?)null);
        var used = new HashSet<SideExit>();
        foreach (var n in names)
        {
            var hit = exits.FirstOrDefault(e => Norm(e.Display) == Norm(n) || Norm(e.Name) == Norm(n));
            if (hit != null) { result[n] = hit.Zones; used.Add(hit); }
        }
        foreach (var n in names.Where(n => result[n] == null))
        {
            var k = Norm(n);
            var hit = exits.Where(e => !used.Contains(e)).FirstOrDefault(e =>
            {
                var d = Norm(e.Display);
                return d.Length >= 5 && k.Length >= 5 && (d.Contains(k) || k.Contains(d));
            });
            if (hit != null) { result[n] = hit.Zones; used.Add(hit); }
        }
        // One character off ("ZB-013" in the data for the game's "ZB-1013"), only when that pairing is the only one possible.
        var left = names.Where(n => result[n] == null).ToList();
        foreach (var n in left)
        {
            var k = Norm(n);
            var hits = exits.Where(e => !used.Contains(e) && OneEdit(k, Norm(e.Display))).ToList();
            if (hits.Count != 1 || left.Count(o => o != n && OneEdit(Norm(o), Norm(hits[0].Display))) > 0) continue;
            result[n] = hits[0].Zones;
            used.Add(hits[0]);
        }
        return result;
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>True when a and b (5+ characters) differ by one added, dropped or changed character.</summary>
    internal static bool OneEdit(string a, string b)
    {
        if (a.Length < 5 || b.Length < 5 || a == b || Math.Abs(a.Length - b.Length) > 1) return false;
        if (a.Length > b.Length) (a, b) = (b, a);
        int i = 0, j = 0, edits = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (a.Length == b.Length) i++;
            j++;
        }
        return edits + (b.Length - j) + (a.Length - i) <= 1;
    }

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
