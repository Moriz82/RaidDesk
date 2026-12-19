using System.Diagnostics;
using System.Text.Json.Serialization;
using RaidDesk;
using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Logs;
using RaidDesk.Planning;
using RaidDesk.Stash;

var port = 5077;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port" && int.TryParse(args[i + 1], out var p) && p is > 1024 and < 65536) port = p;
}
var url = $"http://127.0.0.1:{port}";

var paths = AppPaths.Resolve(args);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.WebHost.UseUrls(url); // localhost only: nothing outside this PC can reach it
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<LiveState>();
builder.Services.AddSingleton<EventHub>();
builder.Services.AddSingleton<ProgressStore>();
builder.Services.AddSingleton<GameDataService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GameDataService>());
builder.Services.AddSingleton<MapArtService>();
builder.Services.AddSingleton<StoryData>();
builder.Services.AddSingleton<StashStore>();
builder.Services.AddSingleton<StashScanner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StashScanner>());
builder.Services.AddHostedService<LogWatcher>();
builder.Services.AddHostedService<ScreenshotWatcher>();
builder.Services.AddSingleton<ArenaStore>();
builder.Services.AddHostedService<ArenaWatcher>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // The page is tiny; always serve the current version after an update.
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

var hub = app.Services.GetRequiredService<EventHub>();
app.Services.GetRequiredService<ProgressStore>().Changed += () => hub.Publish("progress");
app.Services.GetRequiredService<StashStore>().Changed += () => hub.Publish("stash");
app.Services.GetRequiredService<ArenaStore>().Changed += () => hub.Publish("arena");

static bool ArenaOpen(ArenaSnapshot s) => s.LastActivityAt is { } t && DateTimeOffset.Now - t < TimeSpan.FromMinutes(3);

static object ArenaRow(ArenaMatch m) => new
{
    m.Id,
    m.Map,
    mapName = ArenaNames.Map(m.Map),
    m.Mode,
    modeName = ArenaNames.Mode(m.Mode),
    m.FoundAt,
    m.StartedAt,
    m.EndedAt,
    minutes = m.StartedAt is { } st ? (int)Math.Round(((m.EndedAt ?? DateTimeOffset.Now) - st).TotalMinutes) : 0,
    m.Deaths,
    m.Finished,
    m.Result,
    m.Kills,
};

// ---------- reading ----------

app.MapGet("/api/state", (LiveState live, ProgressStore progress, GameDataService data, SettingsStore settings, StashScanner scanner, StashStore stash, ArenaStore arena) =>
{
    var p = progress.Snapshot(live.Mode);
    var floors = data.Current is { } d ? Planner.ComputeFloors(d, p) : null;
    var s = stash.Snapshot(live.Mode);
    var a = arena.Snapshot();
    return new
    {
        mode = live.Mode,
        modeLabel = GameModes.Label(live.Mode),
        modeSource = live.ModeSource,
        level = p.Level,
        levelFloor = floors?.Level ?? 1,
        levelBecause = floors?.LevelBecause,
        faction = p.Faction,
        sweep = new
        {
            at = p.SweepAt,
            count = p.Tasks.Count(t => t.Value.Source == "sweep"),
            seen = p.Tasks.Count(t => t.Value.Source == "screenshot"),
        },
        stash = new { status = scanner.Status, error = scanner.LastError, file = scanner.LastFile, scannedAt = s.ScannedAt, pages = s.Pages.Count, kinds = s.Items.Count },
        raid = live.Raid,
        arena = new
        {
            open = ArenaOpen(a),
            phase = a.Phase,
            current = a.Current is { } am ? ArenaRow(am) : null,
            logsFolder = a.LogsFolder,
        },
        position = live.Position,
        gameFolder = live.GameFolder,
        logsFolder = live.LogsFolder,
        screenshotsFolder = live.ScreenshotsFolder,
        screenshotKeys = GameKeys.Screenshot(),
        gameVersion = live.GameVersion,
        lastLogEventAt = live.LastLogEventAt,
        data = new { status = data.Status, fetchedAt = data.Current?.FetchedAt, error = data.LastError, mode = data.Current?.Mode },
        settings = settings.Current,
        dataFolder = paths.DataDir,
    };
});

app.MapGet("/api/plan", (LiveState live, ProgressStore progress, GameDataService data, StashStore stash, StoryData story) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    return Results.Ok(Planner.Build(d, p, live.Mode, stash.Snapshot(live.Mode), story.NeedsFor(d, p)));
});

app.MapGet("/api/stash", (LiveState live, StashStore stash, GameDataService data) =>
{
    var s = stash.Snapshot(live.Mode);
    return new
    {
        s.ScannedAt,
        pages = s.Pages.Select(pg => new { pg.File, pg.At, items = pg.Found.Values.Sum(), pg.Unread, pg.Repeats }),
        unreadSample = s.UnreadSample.Take(60),
    };
});

// Locked items: what you keep no matter what.
app.MapGet("/api/keep", (LiveState live, ProgressStore progress, GameDataService data, StashStore stash) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var have = stash.Snapshot(live.Mode).Items;
    return Results.Ok(p.Keep
        .Select(k => (k, item: d.Items.GetValueOrDefault(k.Key)))
        .Where(x => x.item != null)
        .OrderBy(x => x.item!.Name)
        .Select(x => new { x.item!.Id, x.item.Name, x.item.ShortName, x.item.IconLink, bg = x.item.BackgroundColor, keep = x.k.Value, have = have.GetValueOrDefault(x.k.Key) }));
});

app.MapGet("/api/choices", (LiveState live, ProgressStore progress, GameDataService data) =>
    data.Current is { } d ? Results.Ok(Choices.Build(d, progress.Snapshot(live.Mode))) : Results.StatusCode(503));

app.MapGet("/api/story", (LiveState live, ProgressStore progress, GameDataService data, StashStore stash, StoryData story) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    return Results.Ok(new
    {
        available = story.Doc != null,
        story = story.Doc,
        progress = p.Story,
        items = story.ItemsFor(d, p, stash.Snapshot(live.Mode).Items),
        kappaDone = Planner.Tasks(d, p).Count(t => t.Kappa && t.Status == "completed"),
        kappaTotal = d.Tasks.Values.Count(t => t.Kappa),
        lightkeeperDone = Planner.Tasks(d, p).Count(t => t.Lightkeeper && t.Status == "completed"),
        lightkeeperTotal = d.Tasks.Values.Count(t => t.Lightkeeper),
    });
});

app.MapGet("/api/items/search", (string q, GameDataService data) =>
{
    if (data.Current is not { } d || q.Length < 2) return Results.Ok(Array.Empty<object>());
    return Results.Ok(d.Items.Values
        .Where(i => !i.Types.Contains("preset") &&
            (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.ShortName.Contains(q, StringComparison.OrdinalIgnoreCase)))
        .OrderBy(i => i.ShortName.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
        .ThenBy(i => i.Name.Length)
        .Take(12)
        .Select(i => new { i.Id, i.Name, i.ShortName, i.IconLink, bg = i.BackgroundColor }));
});

app.MapGet("/api/tasks", (LiveState live, ProgressStore progress, GameDataService data) =>
    data.Current is { } d
        ? Results.Ok(Planner.Tasks(d, progress.Snapshot(live.Mode)).OrderBy(t => t.Trader).ThenBy(t => t.MinLevel).ThenBy(t => t.Name))
        : Results.StatusCode(503));

app.MapGet("/api/traders", (LiveState live, ProgressStore progress, GameDataService data) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var floors = Planner.ComputeFloors(d, p);
    return Results.Ok(d.Traders.Values
        .Where(t => t.Levels.Length > 0)
        .OrderBy(t => t.Name)
        .Select(t => new
        {
            t.Id, t.Name, t.ImageLink,
            level = p.TraderLevels.GetValueOrDefault(t.Id),
            floor = floors.Traders.GetValueOrDefault(t.Id),
            t.Levels,
        }));
});

app.MapGet("/api/hideout", (LiveState live, ProgressStore progress, GameDataService data, StashStore stash) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var s = stash.Snapshot(live.Mode);
    return Results.Ok(new { scanned = s.ScannedAt, stations = Planner.Hideout(d, p, s) });
});

app.MapGet("/api/map/{mapId}", (string mapId, LiveState live, ProgressStore progress, GameDataService data, SettingsStore settings) =>
{
    if (data.Current is not { } d || !d.Maps.TryGetValue(mapId, out var map)) return Results.NotFound();
    var p = progress.Snapshot(live.Mode);

    // Objective spots for quests you have active or can start, on this map (and its variants with the same name).
    var sameMap = d.Maps.Values.Where(m => m.Name == map.Name).Select(m => m.Id).ToHashSet();
    var views = Planner.Tasks(d, p).Where(t => t.Status is "active" or "available").ToDictionary(t => t.Id);
    var objectives = views.Values
        .Select(v => (view: v, task: d.Tasks[v.Id]))
        .SelectMany(x => x.task.Objectives
            .Where(o => !o.Optional || o.Zones.Length > 0)
            .Where(o => o.Count > p.Objectives.GetValueOrDefault(o.Id))
            .SelectMany(o => o.Zones.Where(z => sameMap.Contains(z.MapId))
                .Select(z => new
                {
                    task = x.task.Name, taskId = x.task.Id, status = x.view.Status, trader = x.view.Trader, percent = x.view.Percent,
                    objectiveId = o.Id, text = o.Description, type = o.Type, count = o.Count, z.Position, z.Outline,
                })))
        .ToArray();

    var extras = map.Extras;
    var view = settings.Current.MapViews.GetValueOrDefault(mapId) ?? new MapViewSettings();
    return Results.Ok(new
    {
        map.Id,
        map.Name,
        map.NormalizedName,
        map.CardinalRotation,
        map.RaidMinutes,
        extracts = map.Extracts,
        transits = map.Transits.Select(t => new { t.Name, t.Kind, t.Position, t.Outline, target = d.MapName(t.TargetMapId) }),
        silhouette = map.Silhouette,
        bosses = map.Bosses,
        objectives,
        spawns = extras?.Spawns ?? [],
        locks = (extras?.Locks ?? []).Select(l => new { l.Position, l.Type, l.NeedsPower, key = d.ItemName(l.KeyId), keyId = l.KeyId }),
        hazards = extras?.Hazards ?? [],
        switches = extras?.Switches ?? [],
        containers = extras?.Containers ?? [],
        btrStops = extras?.BtrStops ?? [],
        guns = extras?.Guns ?? [],
        view,
        headingOffset = settings.Current.HeadingOffset,
    });
});

// tarkov.dev's drawn map for this map: picture, floors and how game coordinates line up with it.
app.MapGet("/api/mapart/{mapId}", async (string mapId, GameDataService data, MapArtService art, CancellationToken ct) =>
{
    if (data.Current is not { } d || !d.Maps.TryGetValue(mapId, out var map)) return Results.NotFound();
    var entry = await art.EntryAsync(map.NormalizedName, ct);
    return entry == null ? Results.NoContent() : Results.Text(entry.ToJsonString(), "application/json");
});

app.MapGet("/api/mapfile/{**path}", async (string path, MapArtService art, HttpContext ctx, CancellationToken ct) =>
{
    try
    {
        var groups = ctx.Request.Query["g"].ToString();
        var file = groups.Length > 0 ? await art.SvgFloorsAsync(path, groups, ct) : await art.FileAsync(path, ct);
        if (file == null) return Results.NotFound();
        ctx.Response.Headers.CacheControl = "public, max-age=604800";
        return Results.Bytes(file.Value.Bytes, file.Value.ContentType);
    }
    catch (HttpRequestException)
    {
        return Results.StatusCode(502);
    }
});

app.MapGet("/api/maps", (GameDataService data) =>
    data.Current is { } d
        ? Results.Ok(d.Maps.Values.OrderBy(m => m.Name).Select(m => new { m.Id, m.Name, playable = m.Extracts.Length > 0 }))
        : Results.StatusCode(503));

app.MapGet("/api/feed", (LiveState live) => live.Feed());

app.MapGet("/api/raids", (ProgressStore progress) => Enumerable.Reverse(progress.Raids()).Take(100));

// Arena: matches from Arena's own logs, and the EFT quests Arena counts for.
app.MapGet("/api/arena", (ArenaStore arena, LiveState live, ProgressStore progress, GameDataService data) =>
{
    var s = arena.Snapshot();
    var today = DateTime.Today;
    var todays = s.Matches.Where(m => m.StartedAt?.LocalDateTime.Date == today).ToArray();
    var quests = data.Current is { } d ? ArenaQuests.Build(d, progress.Snapshot(live.Mode), s.Matches, s.Current) : null;
    return new
    {
        open = ArenaOpen(s),
        phase = s.Phase,
        logsFolder = s.LogsFolder,
        lastActivityAt = s.LastActivityAt,
        current = s.Current is { } c ? ArenaRow(c) : null,
        today = new
        {
            matches = todays.Length,
            finished = todays.Count(m => m.Finished),
            minutes = (int)Math.Round(todays.Sum(m => ((m.EndedAt ?? m.StartedAt!.Value) - m.StartedAt!.Value).TotalMinutes)),
            deaths = todays.Sum(m => m.Deaths),
            wins = todays.Count(m => m.Result == "win"),
            losses = todays.Count(m => m.Result == "loss"),
            kills = todays.Sum(m => m.Kills ?? 0),
            byMode = todays.GroupBy(m => ArenaNames.Mode(m.Mode)).Select(g => new { mode = g.Key, count = g.Count() }).OrderByDescending(x => x.count),
        },
        recent = s.Matches.AsEnumerable().Reverse().Take(10).Select(ArenaRow),
        total = s.Matches.Length,
        quests,
    };
});

// ---------- changing (all local; nothing is sent anywhere) ----------

app.MapPost("/api/tasks/{id}", (string id, StatusBody body, LiveState live, ProgressStore progress) =>
{
    var status = body.Status is "active" or "completed" or "failed" ? body.Status : null;
    progress.SetTask(live.Mode, id, status, "manual", DateTimeOffset.Now);
    return Results.NoContent();
});

// Works out finished quests from your Tasks screenshots (see Planner.SweepFinished). ?dry=true only lists them.
app.MapPost("/api/tasks/sweep", (bool? dry, LiveState live, ProgressStore progress, GameDataService data) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    if (p.Level == null) return Results.Conflict(new { error = "Type your level first (top right)." });
    if (p.Tasks.Count(t => t.Value.Source == "screenshot") < 10)
        return Results.Conflict(new { error = "Take a screenshot of every page of your Tasks tab in game first (Story, Side and Operational)." });
    var found = Planner.SweepFinished(d, p);
    if (dry != true)
    {
        progress.ReplaceSweep(live.Mode, found, DateTimeOffset.Now, auto: false);
        live.AddFeed("task", $"Marked {found.Count} quests finished: unlocked for you but not on your Tasks screenshots.");
    }
    return Results.Ok(new { count = found.Count, quests = found.Select(id => d.Tasks[id].Name).Order() });
});
app.MapPost("/api/tasks/sweep/undo", (LiveState live, ProgressStore progress) =>
{
    progress.UndoSweep(live.Mode);
    live.AddFeed("task", "Undid the quests marked finished from your Tasks screenshots.");
    return Results.NoContent();
});

// Your note on an Arena match: { result: "win" | "loss" | "", kills: n (-1 clears) }. Arena's logs don't record either.
app.MapPost("/api/arena/matches/{id}", (string id, ArenaMarkBody body, ArenaStore arena) =>
    arena.Mark(id, body.Result, body.Kills) ? Results.NoContent() : Results.NotFound());

app.MapPost("/api/objectives/{id}",(string id, CountBody body, LiveState live, ProgressStore progress) =>
{
    progress.SetObjective(live.Mode, id, body.Value);
    return Results.NoContent();
});

app.MapPost("/api/profile", (ProfileBody body, LiveState live, ProgressStore progress) =>
{
    if (body.Level.HasValue) progress.SetLevel(live.Mode, body.Level);
    if (body.Faction != null) progress.SetFaction(live.Mode, body.Faction);
    return Results.NoContent();
});

app.MapPost("/api/traders/{id}", (string id, CountBody body, LiveState live, ProgressStore progress) =>
{
    progress.SetTraderLevel(live.Mode, id, body.Value);
    return Results.NoContent();
});

app.MapPost("/api/hideout/{id}", (string id, CountBody body, LiveState live, ProgressStore progress) =>
{
    progress.SetHideout(live.Mode, id, body.Value);
    return Results.NoContent();
});

app.MapPost("/api/stash/items/{id}", (string id, CountBody body, LiveState live, StashStore stash) =>
{
    stash.SetCount(live.Mode, id, body.Value);
    return Results.NoContent();
});

app.MapPost("/api/keep/{id}", (string id, CountBody body, LiveState live, ProgressStore progress) =>
{
    progress.SetKeep(live.Mode, id, body.Value);
    return Results.NoContent();
});

app.MapPost("/api/story", (StoryBody body, LiveState live, ProgressStore progress) =>
{
    if (new[] { body.Chapter, body.Status, body.Decision, body.Option }.Any(v => v is { Length: > 120 })) return Results.BadRequest();
    if (body.Ending != null) progress.SetEnding(live.Mode, body.Ending == "none" ? null : body.Ending);
    if (body.Chapter != null) progress.SetChapter(live.Mode, body.Chapter, body.Status);
    if (body.Decision != null) progress.SetDecision(live.Mode, body.Decision, body.Option);
    return Results.NoContent();
});

// Reads the screenshots of the last scan again, e.g. after RaidDesk's recognition improved.
// With ?since=<time>, reads every menu screenshot taken since then instead (stash and Tasks screens).
app.MapPost("/api/stash/rescan", (DateTime? since, LiveState live, StashStore stash, StashScanner scanner) =>
{
    var folder = live.ScreenshotsFolder;
    if (folder == null) return Results.Conflict(new { error = "The screenshots folder isn't found yet." });
    var scan = stash.Snapshot(live.Mode).Pages
        .Select(p => Path.Combine(folder, Path.GetFileName(p.File)))
        .Where(File.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    var files = scan;
    if (since is { } from)
    {
        files = Directory.EnumerateFiles(folder, "*.png").Where(f => File.GetLastWriteTime(f) >= from).ToList();
        // Only start the stash scan over when these include some of its screenshots, and then read all of them.
        if (files.Intersect(scan, StringComparer.OrdinalIgnoreCase).Any()) files = files.Union(scan, StringComparer.OrdinalIgnoreCase).ToList();
        else scan = [];
        files = files.OrderBy(File.GetLastWriteTime).ToList();
    }
    if (files.Count == 0) return Results.Conflict(new { error = since == null ? "The last scan's screenshots aren't in the folder any more." : "No screenshots since then." });
    if (scan.Count > 0) stash.Clear(live.Mode);
    foreach (var f in files) scanner.Enqueue(f);
    live.AddFeed("stash", $"Reading {files.Count} screenshot{(files.Count == 1 ? "" : "s")} again.");
    return Results.Ok(new { files = files.Count });
});
// Reads the Tasks screenshots taken since then again (progress bars, statuses); stash screenshots are skipped.
app.MapPost("/api/tasks/reread", (DateTime since, LiveState live, StashScanner scanner) =>
{
    var folder = live.ScreenshotsFolder;
    if (folder == null) return Results.Conflict(new { error = "The screenshots folder isn't found yet." });
    var files = Directory.EnumerateFiles(folder, "*.png").Where(f => File.GetLastWriteTime(f) >= since).OrderBy(File.GetLastWriteTime).ToList();
    foreach (var f in files) scanner.EnqueueTasksOnly(f);
    return Results.Ok(new { files = files.Count });
});
app.MapPost("/api/stash/clear", (LiveState live, StashStore stash) =>
{
    stash.Clear(live.Mode);
    return Results.NoContent();
});

app.MapPost("/api/mode", (StatusBody body, LiveState live) =>
{
    live.SetMode(body.Status ?? "pvp", "manual");
    hub.Publish("state");
    hub.Publish("progress");
    return Results.NoContent();
});

app.MapPost("/api/mapview/{mapId}", (string mapId, MapViewSettings body, SettingsStore settings) =>
{
    settings.Update(s => s.MapViews[mapId] = body);
    hub.Publish("raid");
    return Results.NoContent();
});

app.MapPost("/api/settings", (SettingsBody body, SettingsStore settings) =>
{
    settings.Update(s =>
    {
        if (body.AutoSwitchViews.HasValue) s.AutoSwitchViews = body.AutoSwitchViews.Value;
        if (body.HeadingOffset.HasValue) s.HeadingOffset = body.HeadingOffset.Value;
    });
    hub.Publish("state");
    return Results.NoContent();
});

// ---------- live updates ----------

app.MapGet("/api/events", async (HttpContext ctx, EventHub events) =>
{
    var ct = ctx.RequestAborted;
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    var (id, reader) = events.Subscribe();
    try
    {
        await ctx.Response.WriteAsync("event: hello\ndata: {}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                if (!await reader.WaitToReadAsync(wait.Token)) break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": keep-alive\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
                continue;
            }

            var topics = new HashSet<string>();
            while (reader.TryRead(out var topic)) topics.Add(topic);
            foreach (var topic in topics) await ctx.Response.WriteAsync($"event: {topic}\ndata: {{}}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException)
    {
        // Page closed.
    }
    finally
    {
        events.Unsubscribe(id);
    }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine($"RaidDesk is running at {url}");
    Console.WriteLine($"Your data: {paths.DataDir}");
    Console.WriteLine("Close this window (or press Ctrl+C) to stop it.");
    if (app.Services.GetRequiredService<SettingsStore>().Current.OpenBrowserOnStart && !args.Contains("--no-browser"))
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            Console.WriteLine($"Open {url} in your browser.");
        }
    }
});

app.Run();

internal sealed record StatusBody(string? Status);
internal sealed record CountBody(int Value);
internal sealed record ProfileBody(int? Level, string? Faction);
internal sealed record SettingsBody(bool? AutoSwitchViews, double? HeadingOffset);
internal sealed record ArenaMarkBody(string? Result, int? Kills);
internal sealed record StoryBody(string? Ending, string? Chapter, string? Status, string? Decision, string? Option);
