using System.Text.Json;

namespace RaidDesk.GameData;

/// <summary>
/// Turns json.tarkov.dev's static files into compact records.
/// Names in the base files are translation keys; the *_en files map them to English.
/// Parsing is lenient: a missing or oddly-shaped field becomes an empty value, never an exception.
/// </summary>
public static class GameDataParser
{
    public sealed class Sources
    {
        public required JsonElement Tasks { get; init; }
        public required JsonElement TasksEn { get; init; }
        public required JsonElement Traders { get; init; }
        public required JsonElement TradersEn { get; init; }
        public required JsonElement Hideout { get; init; }
        public required JsonElement HideoutEn { get; init; }
        public required JsonElement Items { get; init; }
        public required JsonElement ItemsEn { get; init; }
        public required JsonElement Maps { get; init; }
        public required JsonElement MapsEn { get; init; }
    }

    public static GameDataSnapshot Build(string mode, DateTimeOffset fetchedAt, Sources s)
    {
        var tasksEn = Translations(s.TasksEn);
        var tradersEn = Translations(s.TradersEn);
        var hideoutEn = Translations(s.HideoutEn);
        var itemsEn = Translations(s.ItemsEn);
        var mapsEn = Translations(s.MapsEn);

        return new GameDataSnapshot
        {
            Mode = mode,
            FetchedAt = fetchedAt,
            Tasks = ParseTasks(Data(s.Tasks), tasksEn),
            Traders = ParseTraders(Data(s.Traders), tradersEn),
            Stations = ParseHideout(Data(s.Hideout), hideoutEn),
            Items = ParseItems(Data(s.Items), itemsEn),
            Maps = ParseMaps(Data(s.Maps), mapsEn),
        };
    }

    private static JsonElement Data(JsonElement root) =>
        root.TryGetProperty("data", out var d) ? d : root;

    private static Dictionary<string, string> Translations(JsonElement root)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        var data = Data(root);
        if (data.ValueKind != JsonValueKind.Object) return dict;
        foreach (var p in data.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String) dict[p.Name] = p.Value.GetString()!;
        }
        return dict;
    }

    private static string Tr(Dictionary<string, string> tr, string key) =>
        key.Length > 0 && tr.TryGetValue(key, out var v) ? v : key;

    // ---------- tasks ----------

    private static Dictionary<string, TaskInfo> ParseTasks(JsonElement data, Dictionary<string, string> tr)
    {
        var result = new Dictionary<string, TaskInfo>();
        var tasks = data.TryGetProperty("tasks", out var t) ? t : data;
        var questItems = new Dictionary<string, string>();
        if (data.TryGetProperty("questItems", out var qi))
        {
            foreach (var q in Values(qi))
            {
                if (Str(q, "id") is { Length: > 0 } qid) questItems[qid] = Tr(tr, Str(q, "name"));
            }
        }

        foreach (var task in Values(tasks))
        {
            var id = Str(task, "id");
            if (id.Length == 0) continue;

            var objectives = Arr(task, "objectives").Select(o =>
            {
                var zones = Arr(o, "zones").Select(z => new ObjectiveZone(Str(z, "map"), V3(z, "position"), Outline(z))).Where(z => !Placeholder(z)).ToArray();
                // A quest item to pick up has no zone, but tarkov.dev lists where it can lie: those spots go on the map.
                if (zones.Length == 0)
                {
                    zones = Arr(o, "possibleLocations")
                        .SelectMany(l => Arr(l, "positions").Select(p => new ObjectiveZone(Str(l, "map"), V3Of(p), [])))
                        .Where(z => z.MapId.Length > 0)
                        .ToArray();
                }
                return new TaskObjective(
                    Id: Str(o, "id"),
                    Description: Tr(tr, Str(o, "description")),
                    Type: Str(o, "type"),
                    Optional: Bool(o, "optional"),
                    Count: Math.Max(1, (int)Num(o, "count", 1)),
                    FoundInRaid: Bool(o, "foundInRaid"),
                    // "Use" objectives (flares, signal pistols) list their items under useAny.
                    ItemIds: Ids(o, "items") is { Length: > 0 } items ? items : Ids(o, "useAny"),
                    MapIds: Ids(o, "maps"),
                    Zones: zones,
                    QuestItem: StrOrNull(o, "questItem") is { } qid && questItems.TryGetValue(qid, out var qn) ? qn : null,
                    Needs: Needs(o, tr));
            }).ToArray();

            // Fail conditions other than "another quest's status": dying, killing the wrong target, the wrong place.
            var failRules = Arr(task, "failConditions")
                .Where(f => Str(f, "type") is { Length: > 0 } ft && ft != "taskStatus")
                .Select(f => new FailRule(
                    Str(f, "id"), Str(f, "type"), Ids(f, "maps"),
                    Arr(f, "zones").Select(z => new ObjectiveZone(Str(z, "map"), V3(z, "position"), Outline(z))).ToArray(),
                    Needs(f, tr),
                    Ids(f, "items") is { Length: > 0 } fi ? fi : Ids(f, "useAny")))
                .ToArray();
            var failZones = failRules.SelectMany(f => f.Zones).ToArray();
            var hidden = objectives
                .Where(o => o.Optional && o.Zones.Length > 0 && failZones.Length > 0
                    && o.Zones.Count(z => failZones.Any(fz => fz.MapId == z.MapId && Near(fz.Position, z.Position, 2))) * 2 >= o.Zones.Length)
                .Select(o => o.Id)
                .ToArray();

            var finish = task.TryGetProperty("finishRewards", out var fr) ? fr : default;
            var start = task.TryGetProperty("startRewards", out var sr) ? sr : default;

            result[id] = new TaskInfo(
                Id: id,
                Name: Tr(tr, Str(task, "name")),
                TraderId: Str(task, "trader"),
                MapId: StrOrNull(task, "map"),
                MinLevel: (int)Num(task, "minPlayerLevel"),
                Faction: Str(task, "factionName") is { Length: > 0 } f ? f : "Any",
                Kappa: Bool(task, "kappaRequired"),
                Lightkeeper: Bool(task, "lightkeeperRequired"),
                Xp: (int)Num(task, "experience"),
                WikiLink: Str(task, "wikiLink"),
                TaskRequirements: Arr(task, "taskRequirements")
                    .Select(r => new TaskRequirement(Str(r, "task"), Ids(r, "status")))
                    .Where(r => r.TaskId.Length > 0)
                    .ToArray(),
                TraderRequirements: Arr(task, "traderRequirements").Select(TraderReq).ToArray(),
                HasUntrackedRequirements: Arr(task, "otherRequirements").Any(),
                Objectives: objectives,
                UnlocksTraders: finish.ValueKind == JsonValueKind.Object ? Ids(finish, "traderUnlock") : [],
                FailConditions: Arr(task, "failConditions")
                    .Where(f => Str(f, "type") == "taskStatus" && Str(f, "task").Length > 0)
                    .Select(f => new TaskRequirement(Str(f, "task"), Ids(f, "status")))
                    .ToArray(),
                Rewards: Rewards(finish),
                Other: Arr(task, "otherRequirements").Select(o => new OtherRequirement(
                    Str(o, "type"), Ids(o, "traders"), StrOrNull(o, "variableId"), StrOrNull(o, "compareMethod"), Num(o, "value"))).ToArray(),
                ImageLink: StrOrNull(task, "taskImageLink"),
                StartItems: start.ValueKind == JsonValueKind.Object
                    ? Arr(start, "items").Select(i => new ItemCount(Str(i, "item"), Math.Max(1, (int)Num(i, "count", 1)))).Where(i => i.ItemId.Length > 0).ToArray()
                    : [],
                Keys: Arr(task, "neededKeys").Select(k => new NeededKeys(Str(k, "map"), Ids(k, "keys"))).Where(k => k.KeyIds.Length > 0).ToArray(),
                FailRules: failRules,
                HiddenObjectives: hidden);
        }
        return result;
    }

    private static bool Near(Vec3 a, Vec3 b, double metres) =>
        Math.Abs(a.X - b.X) <= metres && Math.Abs(a.Z - b.Z) <= metres && Math.Abs(a.Y - b.Y) <= metres * 2;

    private static readonly System.Text.RegularExpressions.Regex BodyPartRx = new(@"([A-Za-z]+)$");

    /// <summary>Health effect names as a player says them ("ChronicStaminaFatigue" is the fatigue debuff).</summary>
    private static string Effect(string e) => e switch
    {
        "Stimulant" => "a stimulant active",
        "ChronicStaminaFatigue" => "fatigue",
        "Intoxication" => "intoxication (poisoned)",
        _ => e.ToLowerInvariant(),
    };

    /// <summary>A zone at exactly 0,0,0 is a placeholder (a whole-map area), not a spot to mark.</summary>
    private static bool Placeholder(ObjectiveZone z) => z.Position == default;

    /// <summary>An objective's (or fail condition's) conditions: gear, weapon, time, distance, targets, keys.</summary>
    private static ObjectiveNeeds Needs(JsonElement o, Dictionary<string, string> tr)
    {
        // Body parts only mean "hits to" on shoot objectives; tarkov.dev copies a health effect's parts up to the objective too.
        var shoot = Str(o, "type") is "" or "shoot";
        string[] IdsOf(JsonElement e) => Values(e)
            .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : Str(x, "id"))
            .Where(s => s.Length > 0).ToArray();
        string[][] Groups(string name) => Arr(o, name)
            .Select(g => g.ValueKind switch
            {
                JsonValueKind.Array => IdsOf(g),
                JsonValueKind.String => [g.GetString()!],
                JsonValueKind.Object => Str(g, "id") is { Length: > 0 } one ? [one] : [],
                _ => [],
            })
            .Where(g => g.Length > 0).ToArray();
        string[] Parts(JsonElement e, string name) => (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default) switch
        {
            { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(x => x.GetString() ?? "").ToArray(),
            { ValueKind: JsonValueKind.String } s => [s.GetString() ?? ""],
            _ => [],
        };
        string Part(string p) => BodyPartRx.Match(p) is { Success: true } m ? m.Groups[1].Value : p;

        string? distance = o.TryGetProperty("distance", out var dist) && dist.ValueKind == JsonValueKind.Object && Num(dist, "value") > 0
            ? $"{Str(dist, "compareMethod")} {Num(dist, "value")} m" : null;
        var health = new List<string>();
        foreach (var (key, who) in new[] { ("healthEffect", "you"), ("playerHealthEffect", "you"), ("enemyHealthEffect", "target") })
        {
            if (!o.TryGetProperty(key, out var h) || h.ValueKind != JsonValueKind.Object) continue;
            var fx = Parts(h, "effects").Select(e => Effect(Tr(tr, e))).ToArray();
            if (fx.Length == 0) continue;
            var secs = h.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.Object ? Num(tm, "value") : 0;
            health.Add($"{who}: {string.Join(" or ", fx)}{(secs > 0 ? $" for {secs:0} s" : "")}");
        }
        var from = NumOrNull(o, "timeFromHour");
        var until = NumOrNull(o, "timeUntilHour");
        var timed = from is { } fh && until is { } uh && (fh != 0 || uh != 0);
        var marker = o.TryGetProperty("markerItem", out var mk) ? mk.ValueKind switch
        {
            JsonValueKind.String => mk.GetString(),
            JsonValueKind.Object => StrOrNull(mk, "id"),
            _ => null,
        } : null;

        var needs = new ObjectiveNeeds(
            Wearing: Groups("wearing"),
            NotWearing: Ids(o, "notWearing"),
            Weapons: Ids(o, "usingWeapon"),
            WeaponMods: Groups("usingWeaponMods"),
            Keys: Groups("requiredKeys"),
            MarkerItem: marker,
            Distance: distance,
            FromHour: timed ? (int)from!.Value : null,
            UntilHour: timed ? (int)until!.Value : null,
            BodyParts: (shoot ? Parts(o, "bodyParts") : []).Select(Part).Where(p => p.Length > 0).Distinct().ToArray(),
            Targets: Arr(o, "targetNames").Select(t => t.GetString() ?? "").Where(t => t.Length > 0).ToArray(),
            HealthEffects: [.. health],
            ExitStatus: Arr(o, "exitStatus").Select(t => t.GetString() ?? "").Where(t => t.Length > 0).ToArray(),
            ExitName: StrOrNull(o, "exitName"));
        return needs.IsEmpty ? ObjectiveNeeds.None : needs;
    }

    private static TaskRewards? Rewards(JsonElement finish)
    {
        if (finish.ValueKind != JsonValueKind.Object) return null;
        return new TaskRewards(
            Items: Arr(finish, "items").Select(i => new ItemCount(Str(i, "item"), Math.Max(1, (int)Num(i, "count", 1))))
                .Where(i => i.ItemId.Length > 0).ToArray(),
            Standing: Arr(finish, "traderStanding").Select(s => new StandingChange(Str(s, "trader"), Num(s, "standing"))).ToArray(),
            Offers: Arr(finish, "offerUnlock").Count(),
            Crafts: Arr(finish, "craftUnlock").Count(),
            Skills: Arr(finish, "skillLevelReward").Select(s => $"{Str(s, "skill")} +{(int)Num(s, "level")}").ToArray(),
            Traders: Ids(finish, "traderUnlock"));
    }

    private static TraderRequirement TraderReq(JsonElement r) => new(
        TraderId: Str(r, "trader"),
        Type: Str(r, "requirementType") is { Length: > 0 } t ? t : "level",
        Compare: Str(r, "compareMethod") is { Length: > 0 } c ? c : ">=",
        Value: Num(r, "value"));

    // ---------- traders ----------

    private static Dictionary<string, TraderInfo> ParseTraders(JsonElement data, Dictionary<string, string> tr)
    {
        var result = new Dictionary<string, TraderInfo>();
        var traders = data.TryGetProperty("traders", out var t) ? t : data;
        foreach (var trader in Values(traders))
        {
            var id = Str(trader, "id");
            if (id.Length == 0) continue;
            result[id] = new TraderInfo(
                Id: id,
                Name: Tr(tr, Str(trader, "name")),
                NormalizedName: Str(trader, "normalizedName"),
                ImageLink: Str(trader, "imageLink"),
                Levels: Arr(trader, "levels").Select(l => new TraderLevel(
                    (int)Num(l, "level"),
                    (int)Num(l, "requiredPlayerLevel"),
                    Num(l, "requiredReputation"),
                    Num(l, "requiredCommerce"))).OrderBy(l => l.Level).ToArray());
        }
        return result;
    }

    // ---------- hideout ----------

    private static Dictionary<string, StationInfo> ParseHideout(JsonElement data, Dictionary<string, string> tr)
    {
        var result = new Dictionary<string, StationInfo>();
        var stations = data.TryGetProperty("hideoutStations", out var h) ? h : data;
        foreach (var station in Values(stations))
        {
            var id = Str(station, "id");
            if (id.Length == 0) continue;
            result[id] = new StationInfo(
                Id: id,
                Name: Tr(tr, Str(station, "name")),
                NormalizedName: Str(station, "normalizedName"),
                ImageLink: Str(station, "imageLink"),
                Levels: Arr(station, "levels").Select(l => new HideoutLevel(
                    Level: (int)Num(l, "level"),
                    ConstructionSeconds: (long)Num(l, "constructionTime"),
                    Items: Arr(l, "itemRequirements").Select(r => new ItemRequirement(
                        Str(r, "item"),
                        Math.Max(1, (int)Num(r, "count", 1)),
                        r.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object && Bool(a, "foundInRaid")))
                        .Where(r => r.ItemId.Length > 0).ToArray(),
                    Stations: Arr(l, "stationLevelRequirements")
                        .Select(r => new StationRequirement(Str(r, "station"), (int)Num(r, "level")))
                        .Where(r => r.StationId.Length > 0).ToArray(),
                    Traders: Arr(l, "traderRequirements").Select(TraderReq).ToArray(),
                    Skills: Arr(l, "skillRequirements")
                        .Select(r => $"{Str(r, "skill")} {(int)Num(r, "level")}".Trim()).ToArray()))
                    .OrderBy(l => l.Level).ToArray());
        }
        return result;
    }

    // ---------- items ----------

    private static Dictionary<string, ItemInfo> ParseItems(JsonElement data, Dictionary<string, string> tr)
    {
        var result = new Dictionary<string, ItemInfo>();
        var items = data.TryGetProperty("items", out var i) ? i : data;
        foreach (var item in Values(items))
        {
            var id = Str(item, "id");
            if (id.Length == 0) continue;

            string? bestTrader = null;
            long bestPrice = 0;
            foreach (var offer in Arr(item, "sellToTrader"))
            {
                var price = (long)Num(offer, "priceRUB");
                if (price > bestPrice)
                {
                    bestPrice = price;
                    bestTrader = Str(offer, "trader");
                }
            }

            long? cheapestBuy = null;
            foreach (var offer in Arr(item, "buyFromTrader"))
            {
                var price = (long)Num(offer, "priceRUB");
                if (price > 0 && (cheapestBuy == null || price < cheapestBuy)) cheapestBuy = price;
            }

            result[id] = new ItemInfo(
                Id: id,
                Name: Tr(tr, Str(item, "name")),
                ShortName: Tr(tr, Str(item, "shortName")),
                Width: Math.Max(1, (int)Num(item, "width", 1)),
                Height: Math.Max(1, (int)Num(item, "height", 1)),
                Avg24hPrice: NumOrNull(item, "avg24hPrice"),
                LastLowPrice: NumOrNull(item, "lastLowPrice"),
                BasePrice: (long)Num(item, "basePrice"),
                MinLevelForFlea: (int)Num(item, "minLevelForFlea"),
                BestTraderId: bestTrader,
                BestTraderPrice: bestPrice,
                CheapestTraderBuyPrice: cheapestBuy,
                IconLink: Str(item, "iconLink"),
                Types: Ids(item, "types"),
                StackMax: Math.Max(1, (int)Num(item, "stackMaxSize", 1)),
                BackgroundColor: Str(item, "backgroundColor") is { Length: > 0 } bg ? bg : "default");
        }
        return result;
    }

    // ---------- maps ----------

    private static Dictionary<string, MapInfo> ParseMaps(JsonElement data, Dictionary<string, string> tr)
    {
        var result = new Dictionary<string, MapInfo>();
        var maps = data.TryGetProperty("maps", out var m) ? m : data;

        // Loot container kinds are listed once, outside the maps.
        var containerKinds = new Dictionary<string, (string Name, string Kind)>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("lootContainers", out var lc))
        {
            foreach (var c in Values(lc))
            {
                var cid = Str(c, "id");
                if (cid.Length > 0) containerKinds[cid] = (Tr(tr, Str(c, "name")), Str(c, "normalizedName"));
            }
        }

        foreach (var map in Values(maps))
        {
            var id = Str(map, "id");
            if (id.Length == 0) continue;

            var extracts = Arr(map, "extracts").Select(e => new MapMarker(
                Name: Tr(tr, Str(e, "name")),
                Kind: Str(e, "faction") is { Length: > 0 } f ? f : "shared",
                Position: V3(e, "position"),
                Outline: Outline(e))).ToArray();

            var transits = Arr(map, "transits").Select(t => new MapMarker(
                Name: Tr(tr, Str(t, "description")),
                Kind: "transit",
                Position: V3(t, "position"),
                Outline: Outline(t),
                TargetMapId: StrOrNull(t, "map"))).ToArray();

            // Loot and spawn positions give a recognisable outline of the map without any map art.
            var points = new List<double>();
            foreach (var p in Arr(map, "lootContainers").Concat(Arr(map, "lootLoose")).Concat(Arr(map, "spawns")))
            {
                if (p.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
                {
                    points.Add(Math.Round(Num(pos, "x"), 1));
                    points.Add(Math.Round(Num(pos, "z"), 1));
                }
            }

            var bosses = Arr(map, "bosses").Select(b => new MapBoss(
                Name: Tr(tr, Str(b, "mob") is { Length: > 0 } key ? key : Str(b, "name")),
                SpawnChance: Num(b, "spawnChance")))
                .Where(b => b.Name.Length > 0)
                .GroupBy(b => b.Name).Select(g => g.OrderByDescending(b => b.SpawnChance).First())
                .ToArray();

            result[id] = new MapInfo(
                Id: id,
                Name: Tr(tr, Str(map, "name")),
                NormalizedName: Str(map, "normalizedName"),
                NameId: Str(map, "nameId"),
                ScenePath: Str(map, "scenePath"),
                CardinalRotation: Num(map, "coordinateToCardinalRotation"),
                RaidMinutes: (int)Num(map, "raidDuration"),
                Extracts: extracts,
                Transits: transits,
                Silhouette: points.ToArray(),
                Bosses: bosses,
                Extras: new MapExtras(
                    Spawns: Arr(map, "spawns").Select(s => new MapSpawn(V3(s, "position"), Ids(s, "sides"), Ids(s, "categories"), Str(s, "zoneName"))).ToArray(),
                    Locks: Arr(map, "locks").Select(l => new MapLock(V3(l, "position"), Str(l, "key"), Str(l, "lockType"), Bool(l, "needsPower")))
                        .Where(l => l.KeyId.Length > 0).ToArray(),
                    Hazards: Arr(map, "hazards").Select(h => new MapPoint(Str(h, "hazardType"), Str(h, "hazardType"), V3(h, "position"), Outline(h))).ToArray(),
                    Switches: Arr(map, "switches").Select(s => new MapPoint(Tr(tr, Str(s, "name")), Str(s, "switchType"), V3(s, "position"), [])).ToArray(),
                    Containers: Arr(map, "lootContainers").Select(c =>
                    {
                        var kind = containerKinds.GetValueOrDefault(Str(c, "lootContainer"), (Name: "Container", Kind: "container"));
                        return new MapPoint(kind.Name, kind.Kind, V3(c, "position"), []);
                    }).ToArray(),
                    BtrStops: Arr(map, "btrStops").Select(b => new MapPoint(Tr(tr, Str(b, "name")), "btr", (b.TryGetProperty("position", out _) ? V3(b, "position") : V3Of(b)), [])).ToArray(),
                    Guns: Arr(map, "stationaryWeapons").Select(g => new MapPoint("Mounted gun", "gun", V3(g, "position"), [])).ToArray()));
        }
        return result;
    }

    // ---------- lenient JSON helpers ----------

    private static IEnumerable<JsonElement> Values(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Select(p => p.Value),
        JsonValueKind.Array => e.EnumerateArray(),
        _ => [],
    };

    private static IEnumerable<JsonElement> Arr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray()
            : [];

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()!
            : "";

    private static string? StrOrNull(JsonElement e, string name) => Str(e, name) is { Length: > 0 } s ? s : null;

    private static double Num(JsonElement e, string name, double fallback = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : fallback;

    private static long? NumOrNull(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? (long)v.GetDouble()
            : null;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>An array of ids, whether stored as plain strings or as objects with an "id".</summary>
    private static string[] Ids(JsonElement e, string name) => Arr(e, name)
        .Select(x => x.ValueKind switch
        {
            JsonValueKind.String => x.GetString()!,
            JsonValueKind.Object => Str(x, "id") is { Length: > 0 } id ? id : Str(x, "trader"),
            _ => "",
        })
        .Where(s => s.Length > 0)
        .ToArray();

    private static Vec3 V3(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object
            ? new Vec3(Num(p, "x"), Num(p, "y"), Num(p, "z"))
            : default;

    private static Vec3 V3Of(JsonElement p) =>
        p.ValueKind == JsonValueKind.Object ? new Vec3(Num(p, "x"), Num(p, "y"), Num(p, "z")) : default;

    private static Vec3[] Outline(JsonElement e) => Arr(e, "outline")
        .Where(p => p.ValueKind == JsonValueKind.Object)
        .Select(p => new Vec3(Num(p, "x"), Num(p, "y"), Num(p, "z")))
        .ToArray();
}
