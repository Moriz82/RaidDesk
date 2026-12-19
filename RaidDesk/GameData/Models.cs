namespace RaidDesk.GameData;

public readonly record struct Vec3(double X, double Y, double Z);

public sealed record TaskRequirement(string TaskId, string[] Statuses);

public sealed record TraderRequirement(string TraderId, string Type, string Compare, double Value);

public sealed record ObjectiveZone(string MapId, Vec3 Position, Vec3[] Outline);

public sealed record TaskObjective(
    string Id,
    string Description,
    string Type,
    bool Optional,
    int Count,
    bool FoundInRaid,
    string[] ItemIds,
    string[] MapIds,
    ObjectiveZone[] Zones);

public sealed record TaskInfo(
    string Id,
    string Name,
    string TraderId,
    string? MapId,
    int MinLevel,
    string Faction,
    bool Kappa,
    bool Lightkeeper,
    int Xp,
    string WikiLink,
    TaskRequirement[] TaskRequirements,
    TraderRequirement[] TraderRequirements,
    bool HasUntrackedRequirements,
    TaskObjective[] Objectives,
    string[] UnlocksTraders,
    TaskRequirement[]? FailConditions = null,
    TaskRewards? Rewards = null,
    OtherRequirement[]? Other = null)
{
    /// <summary>Quests whose status (usually "complete") makes this one fail: the other side of a choice.</summary>
    public TaskRequirement[] FailsWhen => FailConditions ?? [];
}

public sealed record ItemCount(string ItemId, int Count);

public sealed record StandingChange(string TraderId, double Value);

public sealed record TaskRewards(ItemCount[] Items, StandingChange[] Standing, int Offers, int Crafts, string[] Skills, string[] Traders);

/// <summary>1.x unlock conditions tarkov.dev lists but RaidDesk can't check: a trader dialogue choice or a hidden story counter.</summary>
public sealed record OtherRequirement(string Type, string[] TraderIds, string? VariableId, string? Compare, double Value);

public sealed record TraderLevel(int Level, int RequiredPlayerLevel, double RequiredReputation, double RequiredCommerce);

public sealed record TraderInfo(string Id, string Name, string NormalizedName, string ImageLink, TraderLevel[] Levels);

public sealed record ItemRequirement(string ItemId, int Count, bool FoundInRaid);

public sealed record StationRequirement(string StationId, int Level);

public sealed record HideoutLevel(
    int Level,
    long ConstructionSeconds,
    ItemRequirement[] Items,
    StationRequirement[] Stations,
    TraderRequirement[] Traders,
    string[] Skills);

public sealed record StationInfo(string Id, string Name, string NormalizedName, string ImageLink, HideoutLevel[] Levels);

public sealed record ItemInfo(
    string Id,
    string Name,
    string ShortName,
    int Width,
    int Height,
    long? Avg24hPrice,
    long? LastLowPrice,
    long BasePrice,
    int MinLevelForFlea,
    string? BestTraderId,
    long BestTraderPrice,
    long? CheapestTraderBuyPrice,
    string IconLink,
    string[] Types,
    int StackMax = 1,
    string BackgroundColor = "default")
{
    public bool NoFlea => Types.Contains("noFlea");
    public int Slots => Math.Max(1, Width * Height);
}

public sealed record MapMarker(string Name, string Kind, Vec3 Position, Vec3[] Outline, string? TargetMapId = null);

public sealed record MapBoss(string Name, double SpawnChance);

public sealed record MapInfo(
    string Id,
    string Name,
    string NormalizedName,
    string NameId,
    string ScenePath,
    double CardinalRotation,
    int RaidMinutes,
    MapMarker[] Extracts,
    MapMarker[] Transits,
    double[] Silhouette,
    MapBoss[] Bosses,
    MapExtras? Extras = null);

public sealed record MapSpawn(Vec3 Position, string[] Sides, string[] Categories, string Zone);

public sealed record MapLock(Vec3 Position, string KeyId, string Type, bool NeedsPower);

/// <summary>A named spot on a map: hazard, switch, loot container, BTR stop, mounted gun.</summary>
public sealed record MapPoint(string Name, string Kind, Vec3 Position, Vec3[] Outline);

public sealed record MapExtras(
    MapSpawn[] Spawns, MapLock[] Locks, MapPoint[] Hazards, MapPoint[] Switches, MapPoint[] Containers, MapPoint[] BtrStops, MapPoint[] Guns);

/// <summary>One mode's worth of game data from json.tarkov.dev, plus derived lookups.</summary>
public sealed class GameDataSnapshot
{
    public required string Mode { get; init; }
    public required DateTimeOffset FetchedAt { get; init; }
    public required IReadOnlyDictionary<string, TaskInfo> Tasks { get; init; }
    public required IReadOnlyDictionary<string, TraderInfo> Traders { get; init; }
    public required IReadOnlyDictionary<string, StationInfo> Stations { get; init; }
    public required IReadOnlyDictionary<string, ItemInfo> Items { get; init; }
    public required IReadOnlyDictionary<string, MapInfo> Maps { get; init; }

    private Dictionary<string, int>? _unlockCounts;

    public MapInfo? MapByScenePath(string scenePath) =>
        Maps.Values.FirstOrDefault(m => string.Equals(m.ScenePath, scenePath, StringComparison.OrdinalIgnoreCase));

    public MapInfo? MapByNameId(string nameId) =>
        Maps.Values.FirstOrDefault(m => string.Equals(m.NameId, nameId, StringComparison.OrdinalIgnoreCase));

    public string TraderName(string? id) =>
        id != null && Traders.TryGetValue(id, out var t) ? t.Name : "?";

    public string MapName(string? id) =>
        id != null && Maps.TryGetValue(id, out var m) ? m.Name : "Any location";

    public string ItemName(string id) =>
        Items.TryGetValue(id, out var i) ? i.Name : id;

    /// <summary>How many tasks become reachable, directly or indirectly, once this task is completed.</summary>
    public int UnlockCount(string taskId)
    {
        _unlockCounts ??= BuildUnlockCounts();
        return _unlockCounts.GetValueOrDefault(taskId);
    }

    private Dictionary<string, int> BuildUnlockCounts()
    {
        var dependents = new Dictionary<string, List<string>>();
        foreach (var task in Tasks.Values)
        {
            foreach (var req in task.TaskRequirements)
            {
                if (!dependents.TryGetValue(req.TaskId, out var list))
                {
                    dependents[req.TaskId] = list = [];
                }
                list.Add(task.Id);
            }
        }

        var result = new Dictionary<string, int>();
        foreach (var id in Tasks.Keys)
        {
            var seen = new HashSet<string>();
            var stack = new Stack<string>();
            stack.Push(id);
            while (stack.Count > 0)
            {
                if (!dependents.TryGetValue(stack.Pop(), out var next)) continue;
                foreach (var dep in next)
                {
                    if (seen.Add(dep)) stack.Push(dep);
                }
            }
            result[id] = seen.Count;
        }
        return result;
    }
}
