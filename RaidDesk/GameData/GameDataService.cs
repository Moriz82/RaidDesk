using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using RaidDesk.Live;

namespace RaidDesk.GameData;

/// <summary>
/// Downloads public game data from json.tarkov.dev (no account, nothing about you is sent),
/// caches it on disk with ETags, and refreshes it every 30 minutes or when the game mode changes.
/// </summary>
public sealed class GameDataService : BackgroundService
{
    private const string BaseUrl = "https://json.tarkov.dev";
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(30);
    private static readonly string[] Endpoints =
        ["tasks", "tasks_en", "traders", "traders_en", "hideout", "hideout_en", "items", "items_en", "maps", "maps_en"];

    private readonly AppPaths _paths;
    private readonly LiveState _live;
    private readonly EventHub _hub;
    private readonly ILogger<GameDataService> _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _wake = new(0);

    private volatile GameDataSnapshot? _current;

    public GameDataService(AppPaths paths, LiveState live, EventHub hub, ILogger<GameDataService> log)
    {
        _paths = paths;
        _live = live;
        _hub = hub;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(90),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RaidDesk", "0.1"));
        _live.ModeChanged += _ => _wake.Release();
    }

    public GameDataSnapshot? Current => _current;
    public string Status { get; private set; } = "loading";
    public string? LastError { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var lastNetwork = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var mode = _live.Mode;
            try
            {
                // Show cached data instantly on start or mode switch, then refresh from the network.
                if (_current?.Mode != mode && TryLoad(mode, useNetwork: false, ct) is { } cached)
                {
                    Publish(cached, "cached");
                }

                if (_current?.Mode != mode || DateTimeOffset.Now - lastNetwork >= RefreshEvery)
                {
                    var fresh = await LoadAsync(mode, ct);
                    lastNetwork = DateTimeOffset.Now;
                    LastError = null;
                    Publish(fresh, "fresh");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Status = _current == null ? "unavailable" : "stale";
                _log.LogWarning(ex, "Game data refresh failed");
                _hub.Publish("state");
                lastNetwork = DateTimeOffset.Now - RefreshEvery + TimeSpan.FromMinutes(2); // retry in ~2 min
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromMinutes(1), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Publish(GameDataSnapshot snapshot, string status)
    {
        var firstForMode = _current?.Mode != snapshot.Mode;
        _current = snapshot = QuestNotes.Apply(snapshot);
        Status = status;
        if (firstForMode)
        {
            _live.AddFeed("data", $"Game data loaded for {GameModes.Label(snapshot.Mode)} ({snapshot.Tasks.Count} tasks, {snapshot.Items.Count} items)");
        }
        _hub.Publish("data");
    }

    private GameDataSnapshot? TryLoad(string mode, bool useNetwork, CancellationToken ct)
    {
        var dir = CacheDir(mode);
        if (!Endpoints.All(e => File.Exists(Path.Combine(dir, e + ".json")))) return null;
        try
        {
            return Build(mode, File.GetLastWriteTimeUtc(Path.Combine(dir, "tasks.json")), e => File.ReadAllBytes(Path.Combine(dir, e + ".json")));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Cached game data unreadable; will download again");
            return null;
        }
    }

    private async Task<GameDataSnapshot> LoadAsync(string mode, CancellationToken ct)
    {
        var dir = CacheDir(mode);
        Directory.CreateDirectory(dir);
        var files = new Dictionary<string, byte[]>();
        foreach (var endpoint in Endpoints)
        {
            files[endpoint] = await FetchAsync(mode, endpoint, dir, ct);
        }
        return Build(mode, DateTime.UtcNow, e => files[e]);
    }

    private async Task<byte[]> FetchAsync(string mode, string endpoint, string dir, CancellationToken ct)
    {
        var cacheFile = Path.Combine(dir, endpoint + ".json");
        var etagFile = cacheFile + ".etag";

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/{GameModes.Segment(mode)}/{endpoint}");
        if (File.Exists(cacheFile) && File.Exists(etagFile)
            && EntityTagHeaderValue.TryParse(File.ReadAllText(etagFile), out var etag))
        {
            request.Headers.IfNoneMatch.Add(etag);
        }

        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow);
            return await File.ReadAllBytesAsync(cacheFile, ct);
        }
        response.EnsureSuccessStatusCode();

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var tmp = cacheFile + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, cacheFile, overwrite: true);
        if (response.Headers.ETag != null)
        {
            await File.WriteAllTextAsync(etagFile, response.Headers.ETag.ToString(), ct);
        }
        return bytes;
    }

    private static GameDataSnapshot Build(string mode, DateTime fetchedUtc, Func<string, byte[]> read)
    {
        var docs = Endpoints.ToDictionary(e => e, e => JsonDocument.Parse(read(e)));
        try
        {
            return GameDataParser.Build(mode, new DateTimeOffset(fetchedUtc, TimeSpan.Zero), new GameDataParser.Sources
            {
                Tasks = docs["tasks"].RootElement,
                TasksEn = docs["tasks_en"].RootElement,
                Traders = docs["traders"].RootElement,
                TradersEn = docs["traders_en"].RootElement,
                Hideout = docs["hideout"].RootElement,
                HideoutEn = docs["hideout_en"].RootElement,
                Items = docs["items"].RootElement,
                ItemsEn = docs["items_en"].RootElement,
                Maps = docs["maps"].RootElement,
                MapsEn = docs["maps_en"].RootElement,
            });
        }
        finally
        {
            foreach (var d in docs.Values) d.Dispose();
        }
    }

    private string CacheDir(string mode) => Path.Combine(_paths.CacheDir, GameModes.Segment(mode));

    public override void Dispose()
    {
        _http.Dispose();
        _wake.Dispose();
        base.Dispose();
    }
}
