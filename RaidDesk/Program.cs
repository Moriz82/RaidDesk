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
builder.Services.AddSingleton<WikiService>();
builder.Services.AddSingleton<SpawnSidesService>();
builder.Services.AddSingleton<StoryData>();
builder.Services.AddSingleton<StashStore>();
builder.Services.AddSingleton<StashScanner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StashScanner>());
builder.Services.AddHostedService<LogWatcher>();
builder.Services.AddHostedService<ScreenshotWatcher>();
builder.Services.AddSingleton<ArenaStore>();
builder.Services.AddHostedService<ArenaWatcher>();
builder.Services.AddSingleton<ItemCheckService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ItemCheckService>());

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
        spawn = live.Spawn,
        lastSpot = live.LastSpot,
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

// The raid plan: per map, the 3-6 quests that fit together best. ?goal=quick (default), kappa or story.
app.MapGet("/api/raidplan", (string? goal, LiveState live, ProgressStore progress, GameDataService data, StashStore stash, StoryData story) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var s = stash.Snapshot(live.Mode);
    var g = goal switch { "kappa" => RaidGoal.Kappa, "story" => RaidGoal.Story, _ => RaidGoal.Quick };
    var maps = RaidPlanner.Suggest(d, p, g, s.ScannedAt == null ? null : s.Items, g == RaidGoal.Story ? story.FocusFor(d, p) : null);
    return Results.Ok(new { goal = g.ToString().ToLowerInvariant(), scanned = s.ScannedAt != null, maps });
});

// The search box: quests and items (keys are items) by name, the ones starting with the text first.
app.MapGet("/api/search", (string? q, LiveState live, ProgressStore progress, GameDataService data) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    q = q?.Trim() ?? "";
    if (q.Length < 2) return Results.Ok(new { quests = Array.Empty<object>(), items = Array.Empty<object>() });
    bool Has(string s) => s.Contains(q, StringComparison.OrdinalIgnoreCase);
    int Rank(string s) => s.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    return Results.Ok(new
    {
        quests = Planner.Tasks(d, progress.Snapshot(live.Mode)).Where(t => Has(t.Name))
            .OrderBy(t => Rank(t.Name)).ThenBy(t => t.Status switch { "active" => 0, "available" => 1, "locked" => 2, _ => 3 }).ThenBy(t => t.Name)
            .Take(8).Select(t => new { t.Id, t.Name, t.Trader, t.Status, t.Kappa }),
        items = d.Items.Values.Where(i => !i.Types.Contains("preset") && (Has(i.Name) || Has(i.ShortName)))
            .OrderBy(i => Math.Min(Rank(i.Name), Rank(i.ShortName))).ThenBy(i => i.Name.Length)
            .Take(8).Select(i => new { i.Id, i.Name, i.ShortName, i.IconLink, bg = i.BackgroundColor, isKey = i.Types.Contains("keys") }),
    });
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

// Item checks (Shift + click on an item in game), newest first.
app.MapGet("/api/itemchecks", (LiveState live) => live.ItemChecks);

// For checking the item finder on a saved picture: a crop of the screen whose top-left is at (offsetX, offsetY).
app.MapPost("/api/itemchecks/file", async (ItemCheckFileBody b, ItemCheckService check, LiveState live, EventHub hub, CancellationToken ct) =>
{
    if (!File.Exists(b.File)) return Results.NotFound();
    var r = await check.IdentifyAsync(b.File, b.MouseX, b.MouseY, b.OffsetX, b.OffsetY, b.ScreenWidth, b.ScreenHeight, DateTimeOffset.Now, null, ct);
    if (b.Show) { live.AddItemCheck(r); hub.Publish("itemcheck"); }
    return Results.Ok(r);
});

// What an item is worth and what needs it.
app.MapGet("/api/items/{id}/report", (string id, ItemCheckService check, GameDataService data) =>
    data.Current is { } d && check.Report(d, id) is { } r ? Results.Ok(r) : Results.NotFound());

// Every item something needs (quests, Hideout, story, wishlist, locked), with what you have and what it's worth.
app.MapGet("/api/items/needed", (LiveState live, ProgressStore progress, GameDataService data, StashStore stash, StoryData story) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var needs = ItemReports.Needs(d, p, story.NeedsFor(d, p));
    var have = stash.Snapshot(live.Mode).Items;
    var rows = needs.Keys
        .Select(id => ItemReports.For(d, id, needs, have))
        .Where(r => r != null)
        .Select(r => r!)
        .OrderByDescending(r => r.NeedNow > 0 || r.Needs.Any(n => n.Now))
        .ThenByDescending(r => r.Needs.Any(n => n.FoundInRaid))
        .ThenBy(r => r.Name)
        .ToArray();
    return Results.Ok(new { scannedAt = stash.Snapshot(live.Mode).ScannedAt, items = rows });
});

app.MapPost("/api/wishlist/{id}", (string id, CountBody body, LiveState live, ProgressStore progress, GameDataService data) =>
{
    if (data.Current is not { } d || !d.Items.ContainsKey(id)) return Results.NotFound();
    progress.SetWish(live.Mode, id, body.Value);
    hub.Publish("progress");
    return Results.NoContent();
});

app.MapGet("/api/tasks", (LiveState live, ProgressStore progress, GameDataService data) =>
    data.Current is { } d
        ? Results.Ok(Planner.Tasks(d, progress.Snapshot(live.Mode)).OrderBy(t => t.Trader).ThenBy(t => t.MinLevel).ThenBy(t => t.Name))
        : Results.StatusCode(503));

// Everything for one quest's card, laid out like the game's Tasks tab: picture, objectives with progress,
// starting gear, rewards and keys.
app.MapGet("/api/tasks/{id}/card", (string id, LiveState live, ProgressStore progress, GameDataService data) =>
{
    if (data.Current is not { } d || !d.Tasks.TryGetValue(id, out var task)) return Results.NotFound();
    var p = progress.Snapshot(live.Mode);
    var view = Planner.Tasks(d, p).FirstOrDefault(t => t.Id == id);
    object Item(string itemId, int count) => d.Items.TryGetValue(itemId, out var i)
        ? new { id = itemId, i.Name, i.ShortName, i.IconLink, bg = i.BackgroundColor, count }
        : new { id = itemId, Name = itemId, ShortName = "", IconLink = "", bg = "default", count };
    var rewards = task.Rewards;
    var note = QuestNotes.For(task.Id);
    return Results.Ok(new
    {
        task.Id,
        task.Name,
        setup = QuestGuide.For(d, task, p.Objectives),
        howTo = note?.HowTo ?? [],
        warnings = note?.Warnings ?? [],
        trader = d.TraderName(task.TraderId),
        traderImage = d.Traders.TryGetValue(task.TraderId, out var tr) ? tr.ImageLink : null,
        status = view?.Status ?? "locked",
        source = view?.Source,
        percent = view?.Percent,
        task.MinLevel,
        task.Kappa,
        task.Lightkeeper,
        image = task.ImageLink,
        task.WikiLink,
        map = task.MapId != null ? d.MapName(task.MapId) : null,
        maps = (view?.MapIds ?? []).Select(d.MapName).Distinct().ToArray(),
        objectives = task.Objectives.Where(o => !task.IsHidden(o.Id)).Select(o => new
        {
            o.Id,
            text = o.Description,
            o.Type,
            o.Count,
            done = Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id)),
            o.Optional,
            o.FoundInRaid,
            o.QuestItem,
            items = o.ItemIds.Take(8).Select(i => Item(i, 1)).ToArray(),
            mapIds = o.MapIds.Concat(o.Zones.Select(z => z.MapId)).Distinct().ToArray(),
        }),
        start = (task.StartItems ?? []).Select(i => Item(i.ItemId, i.Count)),
        rewards = new
        {
            xp = task.Xp,
            items = (rewards?.Items ?? []).Select(i => Item(i.ItemId, i.Count)),
            standing = (rewards?.Standing ?? []).Select(s => new { trader = d.TraderName(s.TraderId), value = s.Value }),
            offers = rewards?.Offers ?? 0,
            crafts = rewards?.Crafts ?? 0,
            skills = rewards?.Skills ?? [],
            traders = (rewards?.Traders ?? []).Select(d.TraderName),
        },
        keys = (task.Keys ?? []).Select(k => new { mapId = k.MapId, map = d.MapName(k.MapId), items = k.KeyIds.Select(i => Item(i, 1)) }),
    });
});

// The wiki's page for a quest: the trader's words, the guide, and its pictures matched to objectives.
// With ?map=: bySpot gives each of the quest's places on that map ("objectiveId:spot") its own pictures.
app.MapGet("/api/wiki/task/{id}", async (string id, string? map, GameDataService data, WikiService wiki, MapArtService art, CancellationToken ct) =>
{
    if (data.Current is not { } d || !d.Tasks.TryGetValue(id, out var task)) return Results.NotFound();
    var page = await wiki.QuestAsync(task, ct);
    if (page == null) return Results.NoContent();
    var objectives = task.Objectives.Where(o => !task.IsHidden(o.Id)).ToArray();
    var note = QuestNotes.For(task.Id);
    Dictionary<string, int[]>? bySpot = null;
    if (map != null && d.Maps.TryGetValue(map, out var m))
    {
        var sameMap = d.Maps.Values.Where(x => x.Name == m.Name).Select(x => x.Id).ToHashSet();
        var landmarks = await Landmarks(d, m, art, ct);
        var spots = WikiParser.SpotsOn(task, sameMap);
        bySpot = WikiParser.MatchSpots(objectives, page.Images, spots, landmarks);
        // Hand-checked picks (GameData\quest-notes.json) win over the guesses.
        foreach (var s in spots)
        {
            var key = $"{s.ObjectiveId}:{s.Index}";
            if (QuestNotes.PhotoPicks(note, key, page.Images, m.Name) is { } picks) bySpot[key] = picks;
        }
    }
    static string Proxy(string url) => "/api/wiki/img?u=" + Uri.EscapeDataString(url);
    return Results.Ok(new
    {
        page.Title,
        page.Url,
        page.Dialogue,
        page.Guide,
        images = page.Images.Select(i => new { src = Proxy(i.Url), full = Proxy(WikiParser.Sized(i.Url, 1600)), i.Caption, i.Group }),
        byObjective = WikiParser.Match(objectives, page.Images),
        bySpot,
        locations = page.Locations ?? [],
        notices = page.Notices ?? [],
        warnings = page.Warnings ?? [],
        page.FetchedAt,
    });
});

// For checking quests by hand: every quest you haven't finished with its wiki page, objectives, spots (with the
// named places near each), the pictures RaidDesk picks for each spot, and where tarkov.dev and the wiki disagree.
// Downloads wiki pages it doesn't have yet, so the first call takes minutes. ?ids=a,b limits it.
app.MapGet("/api/dev/quests", async (string? ids, LiveState live, ProgressStore progress, GameDataService data, WikiService wiki, MapArtService art, CancellationToken ct) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    var only = ids?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    var views = Planner.Tasks(d, p).Where(v => only?.Contains(v.Id) ?? v.Status is not ("completed" or "failed")).ToList();
    var landmarks = new Dictionary<string, List<Landmark>>();
    var result = new List<object>();
    foreach (var v in views)
    {
        var task = d.Tasks[v.Id];
        var page = await wiki.QuestAsync(task, ct);
        var objectives = task.Objectives.Where(o => !task.IsHidden(o.Id)).ToArray();
        var wikiMaps = page == null ? null : WikiParser.LocationNames(page, d.Maps.Values.Select(m => m.Name));
        var issues = new List<string>();
        var spotsOut = new List<object>();
        var autoPicks = new Dictionary<string, int[]>();
        foreach (var name in objectives.SelectMany(o => o.Zones).Select(z => d.MapName(z.MapId)).Distinct())
        {
            var m = d.Maps.Values.First(x => x.Name == name);
            var sameMap = d.Maps.Values.Where(x => x.Name == name).Select(x => x.Id).ToHashSet();
            if (!landmarks.TryGetValue(name, out var lm)) landmarks[name] = lm = await Landmarks(d, m, art, ct);
            var spots = WikiParser.SpotsOn(task, sameMap);
            if (page != null)
                foreach (var kv in WikiParser.MatchSpots(objectives, page.Images, spots, lm)) autoPicks[$"{kv.Key}@{name}"] = kv.Value;
            foreach (var s in spots)
            {
                var near = lm.Select(l => (l.Name, dist: Math.Round(Math.Sqrt((l.X - s.X) * (l.X - s.X) + (l.Z - s.Z) * (l.Z - s.Z)))))
                    .Where(x => x.dist <= 60).OrderBy(x => x.dist).DistinctBy(x => x.Name).Take(5).Select(x => $"{x.Name} {x.dist} m").ToArray();
                spotsOut.Add(new { key = $"{s.ObjectiveId}:{s.Index}", map = name, x = Math.Round(s.X, 1), y = Math.Round(s.Y, 1), z = Math.Round(s.Z, 1), near });
            }
            if (wikiMaps != null && !wikiMaps.Contains(name))
                issues.Add($"spots on {name}, but the wiki's Location is {string.Join(", ", page!.Locations ?? [])}");
        }
        result.Add(new
        {
            v.Id, v.Name, v.Trader, v.Status, v.MinLevel, v.Kappa,
            // The maps the raid planner files this quest under (Now page, Map rail).
            plannerMaps = v.MapIds.Select(d.MapName).Distinct(),
            objectives = objectives.Select(o => new
            {
                o.Id, o.Type, text = o.Description, o.Optional, o.Count,
                items = o.ItemIds.Take(6).Select(d.ItemName),
                itemCount = o.ItemIds.Length,
                questItem = o.QuestItem,
                maps = o.MapIds.Concat(o.Zones.Select(z => z.MapId)).Select(d.MapName).Distinct(),
                spots = o.Zones.Length,
                // How RaidDesk ticks it: a screenshot on the spot, the Tasks tab (counts/ticks/percent), or the logs when the quest ends.
                tracking = SpotCheck.Ticks(o) && o.Zones.Length > 0
                    ? $"screenshot on the spot ({(o.Count > 1 && o.Zones.Length > 1 ? "+1 per spot" : "whole objective")}), Tasks tab, or by hand"
                    : "Tasks tab screenshot (counts and ticks), or by hand",
                needs = o.Needs is { IsEmpty: false } n ? n : null,
            }),
            hidden = task.HiddenObjectives ?? [],
            setup = QuestGuide.For(d, task),
            fails = (task.FailRules ?? []).Select(f => QuestGuide.FailText(d, f) ?? $"(not shown) {f.Type}"),
            traps = (task.FailRules ?? []).SelectMany(f => f.Zones).Select(z => $"{d.MapName(z.MapId)} {Math.Round(z.Position.X)},{Math.Round(z.Position.Z)}").Take(25),
            wiki = page == null ? null : new
            {
                page.Url, page.Locations, page.Notices, page.Objectives, page.Guide, page.Warnings,
                images = page.Images.Select((i, n) => $"#{n} [{i.Group}] {i.Caption}"),
            },
            spots = spotsOut,
            autoPicks,
            note = QuestNotes.For(task.Id),
            issues,
        });
    }
    return Results.Ok(result);
});

// What to take into a raid for the quests you picked: items to plant, mark or use, keys, gear to wear, weapons,
// conditions, and what fails each quest. ?tasks=id,id&map=mapId (map optional: everything the quests need).
app.MapGet("/api/setup", (string tasks, string? map, LiveState live, ProgressStore progress, GameDataService data, StashStore stash, WikiService wiki) =>
{
    if (data.Current is not { } d) return Results.StatusCode(503);
    var p = progress.Snapshot(live.Mode);
    HashSet<string>? mapIds = null;
    if (map != null && d.Maps.TryGetValue(map, out var m)) mapIds = d.Maps.Values.Where(x => x.Name == m.Name).Select(x => x.Id).ToHashSet();
    var list = tasks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(d.Tasks.ContainsKey).Distinct().Take(40).Select(id => d.Tasks[id]).ToArray();
    var setups = list.Select(t => (task: t, setup: QuestGuide.For(d, t, p.Objectives, mapIds))).ToArray();

    var scan = stash.Snapshot(live.Mode);
    // The same item for several quests is one line with the counts added up.
    var bring = setups.SelectMany(x => x.setup.Bring.Select(b => (b, x.task)))
        .GroupBy(x => x.b.Id)
        .Select(g => new { id = g.Key, have = scan.Items.GetValueOrDefault(g.Key), name = g.First().b.Name, count = g.Sum(x => x.b.Count), forWhat = g.Select(x => $"{x.task.Name}: {x.b.For}").Distinct().ToArray(), icon = d.Items.GetValueOrDefault(g.Key)?.IconLink, bg = d.Items.GetValueOrDefault(g.Key)?.BackgroundColor })
        .ToArray();
    var keys = setups.SelectMany(x => x.setup.Keys.Select(k => (k, x.task)))
        .GroupBy(x => x.k.Id)
        .Select(g => new { id = g.Key, have = scan.Items.GetValueOrDefault(g.Key), name = g.First().k.Name, forWhat = g.Select(x => x.task.Name).Distinct().ToArray(), icon = d.Items.GetValueOrDefault(g.Key)?.IconLink, bg = d.Items.GetValueOrDefault(g.Key)?.BackgroundColor })
        .ToArray();

    // Warnings are what fails a quest (the game data's fail rules, and notes that say "fail"): always shown.
    // Tips are the rest of the hand-checked notes and the wiki's warnings (when its page is already here): one click away.
    var warnings = new List<GuideLine>();
    var tips = new List<GuideLine>();
    foreach (var (t, s) in setups)
    {
        warnings.AddRange(s.Fails.Where(f => f.Kind != "quest")); // which quest rules out which isn't about this raid
        var notes = QuestNotes.For(t.Id)?.Warnings is { Length: > 0 } nw ? nw
            : wiki.Cached(t) is { Warnings: { Length: > 0 } ww } ? ww.Take(3).ToArray() : [];
        foreach (var w in notes)
            (QuestNotes.SaysFail(w) ? warnings : tips).Add(new GuideLine(w, t.Id, t.Name));
    }
    return Results.Ok(new
    {
        scanned = scan.ScannedAt != null,
        bring,
        keys,
        wear = setups.SelectMany(x => x.setup.Wear),
        weapon = setups.SelectMany(x => x.setup.Weapon),
        conditions = setups.SelectMany(x => x.setup.Conditions),
        warnings,
        tips,
    });
});

// Named places with positions, for tying wiki pictures to spots: the drawn map's labels, extracts, transits,
// locked doors (by their key's name), switches and BTR stops.
static async Task<List<Landmark>> Landmarks(GameDataSnapshot d, MapInfo m, MapArtService art, CancellationToken ct)
{
    var list = new List<Landmark>();
    void Add(string? name, Vec3 p) { if (!string.IsNullOrWhiteSpace(name) && p != default) list.Add(new Landmark(name, p.X, p.Z)); }
    foreach (var e in m.Extracts) Add(e.Name, e.Position);
    foreach (var t in m.Transits) Add(t.Name, t.Position);
    if (m.Extras is { } x)
    {
        foreach (var l in x.Locks) Add(d.ItemName(l.KeyId), l.Position);
        foreach (var s in x.Switches) Add(s.Name, s.Position);
        foreach (var b in x.BtrStops) Add(b.Name, b.Position);
    }
    try
    {
        if (await art.EntryAsync(m.NormalizedName, ct) is { } entry && entry["labels"] is System.Text.Json.Nodes.JsonArray labels)
        {
            foreach (var l in labels)
            {
                if (l?["text"]?.GetValue<string>() is not { } text || l["position"] is not System.Text.Json.Nodes.JsonArray pos || pos.Count < 2) continue;
                Add(text, new Vec3(pos[0]!.GetValue<double>(), 0, pos[1]!.GetValue<double>()));
            }
        }
    }
    catch (Exception ex) when (ex is not OperationCanceledException) { /* labels are a bonus */ }
    return list;
}

// Which extracts each spawn zone can use on this map, and where the PMC spawns of each zone are.
app.MapGet("/api/map/{mapId}/sides", async (string mapId, GameDataService data, SpawnSidesService sides, CancellationToken ct) =>
{
    if (data.Current is not { } d || !d.Maps.TryGetValue(mapId, out var map)) return Results.NotFound();
    var s = await sides.ForMapAsync(map.NameId, ct);
    if (s == null || s.Spawns.Length == 0) return Results.NoContent();
    var zones = s.Spawns.GroupBy(x => x.Zone).Select(g => g.Key).Order().ToArray();
    var byName = SpawnSides.Match(map.Extracts.Where(e => e.Kind != "scav").Select(e => e.Name), s.Exits);
    return Results.Ok(new
    {
        source = "SPT's copy of the game's location data (github.com/sp-tarkov), " + s.FetchedAt.ToString("yyyy-MM-dd"),
        zones,
        spawns = s.Spawns.Select(x => new { x.X, x.Y, x.Z, x.Zone }),
        extracts = byName.Select(kv => new { name = kv.Key, zones = kv.Value }),
    });
});

app.MapGet("/api/wiki/img", async (string u, WikiService wiki, HttpContext ctx, CancellationToken ct) =>
{
    var file = await wiki.ImageAsync(u, ct);
    if (file == null) return Results.NotFound();
    ctx.Response.Headers.CacheControl = "public, max-age=604800";
    return Results.Bytes(file.Value.Bytes, file.Value.ContentType);
});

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
            .Where(o => !x.task.IsHidden(o.Id))
            .Where(o => !o.Optional || o.Zones.Length > 0)
            .Where(o => o.Count > p.Objectives.GetValueOrDefault(o.Id))
            // spot: which of the objective's places on this map (numbered like WikiParser.SpotsOn, for its pictures).
            .SelectMany(o => o.Zones.Where(z => sameMap.Contains(z.MapId))
                .Select((z, spot) => new
                {
                    task = x.task.Name, taskId = x.task.Id, status = x.view.Status, trader = x.view.Trader, percent = x.view.Percent,
                    image = x.task.ImageLink,
                    objectiveId = o.Id, spot, text = o.Description, type = o.Type, count = o.Count, done = p.Objectives.GetValueOrDefault(o.Id), z.Position, z.Outline,
                })))
        .ToArray();

    // Places where doing the thing fails a quest you have (Hot Wheels: marking wheels on Customs).
    var traps = views.Values
        .Select(v => d.Tasks[v.Id])
        .SelectMany(t => (t.FailRules ?? []).SelectMany(f => f.Zones.Where(z => sameMap.Contains(z.MapId))
            .Select(z => new { taskId = t.Id, task = t.Name, text = QuestGuide.FailText(d, f) ?? "Fails the quest", z.Position })))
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
        traps,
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
    if (body.Spot != null) progress.SetObjectiveAtSpot(live.Mode, id, body.Value, body.Undo ? null : body.Spot, body.Undo ? body.Spot : null);
    else progress.SetObjective(live.Mode, id, body.Value);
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
        if (body.ItemCheck.HasValue) s.ItemCheck = body.ItemCheck.Value;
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
/// <param name="Spot">With a screenshot spot ("x,z"): remember it as done there, or with Undo, forget it.</param>
internal sealed record CountBody(int Value, string? Spot = null, bool Undo = false);
internal sealed record ProfileBody(int? Level, string? Faction);
internal sealed record SettingsBody(bool? AutoSwitchViews, double? HeadingOffset, bool? ItemCheck = null);
internal sealed record ArenaMarkBody(string? Result, int? Kills);
internal sealed record StoryBody(string? Ending, string? Chapter, string? Status, string? Decision, string? Option);
/// <summary>A saved picture of part of the screen, where its top-left was and where the mouse was (screen pixels).</summary>
internal sealed record ItemCheckFileBody(string File, double MouseX, double MouseY, double OffsetX, double OffsetY, int ScreenWidth = 2560, int ScreenHeight = 1440, bool Show = false);
