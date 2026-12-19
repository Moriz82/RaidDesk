using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Planning;

namespace RaidDesk.Tests;

public class PlannerTests
{
    private const string Prapor = "prapor";

    private static TaskInfo Task(string id, int minLevel = 1, string[]? after = null, string faction = "Any", int ll = 0) => new(
        Id: id,
        Name: id.ToUpperInvariant(),
        TraderId: Prapor,
        MapId: "customs",
        MinLevel: minLevel,
        Faction: faction,
        Kappa: false,
        Lightkeeper: false,
        Xp: 1000,
        WikiLink: "",
        TaskRequirements: (after ?? []).Select(a => new TaskRequirement(a, ["complete"])).ToArray(),
        TraderRequirements: ll > 0 ? [new TraderRequirement(Prapor, "level", ">=", ll)] : [],
        HasUntrackedRequirements: false,
        Objectives: [new TaskObjective(id + "-o", "do it", "visit", false, 1, false, [], ["customs"], [])],
        UnlocksTraders: []);

    private static GameDataSnapshot Data(params TaskInfo[] tasks) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo> { [Prapor] = new(Prapor, "Prapor", "prapor", "", []) },
        Stations = new Dictionary<string, StationInfo>(),
        Items = new Dictionary<string, ItemInfo>(),
        Maps = new Dictionary<string, MapInfo>
        {
            ["customs"] = new("customs", "Customs", "customs", "bigmap", "maps/customs_preset.bundle", 180, 35, [], [], [], []),
        },
    };

    private static ModeProgress Progress(params (string Id, string Status)[] tasks)
    {
        var p = new ModeProgress { Level = 20 };
        foreach (var (id, status) in tasks) p.Tasks[id] = new TaskProgress { Status = status, Source = "log" };
        return p;
    }

    [Fact]
    public void Active_task_implies_its_chain_is_completed()
    {
        var data = Data(Task("a"), Task("b", after: ["a"]), Task("c", after: ["b"]));
        var status = Planner.EffectiveStatus(data, Progress(("c", "active")));

        Assert.Equal(("completed", "inferred"), status["b"]);
        Assert.Equal(("completed", "inferred"), status["a"]);
        Assert.Equal(("active", "log"), status["c"]);
    }

    // 1.x side quests unlock on hidden per-trader counters ("globalVariable >= 3") instead of prerequisite quests.
    [Fact]
    public void Tasks_sweep_marks_provably_unlocked_quests_that_are_not_running_as_finished()
    {
        OtherRequirement Counter(double v) => new("globalVariable", [], "prapor-line", ">=", v);
        var data = Data(
            Task("running") with { Other = [Counter(5)] },          // on the Tasks tab: proves the counter is at least 5
            Task("debut"),                                           // no conditions at all
            Task("cans", after: ["debut"]),                          // unlocked once debut is done
            Task("batch3") with { Other = [Counter(3)] },            // counter 3 <= 5: unlocked
            Task("batch7") with { Other = [Counter(7)] },            // counter 7 not proven
            Task("high", minLevel: 40),                              // above your level
            Task("part1") with { Name = "Line - Part 1" },
            Task("part2") with { Name = "Line - Part 2", TaskRequirements = [new TaskRequirement("part1", ["complete", "active"])] },
            Task("zone") with { Name = "Event [PVP ZONE]" },
            Task("other") with { TraderId = "skier" },               // nothing running with this trader
            Task("left") with { FailConditions = [new TaskRequirement("right", ["complete"])] },
            Task("right"));
        var p = Progress(("running", "active"), ("part1", "active"));
        p.Level = 32;
        foreach (var t in p.Tasks.Values) t.Source = "screenshot";

        var finished = Planner.SweepFinished(data, p).Order().ToArray();

        Assert.Equal(["batch3", "cans", "debut"], finished);

        // Unproven counters show as locked, not "can start".
        var views = Planner.Tasks(data, p).ToDictionary(t => t.Id);
        Assert.Equal("locked", views["batch7"].Status);
        Assert.Equal("available", views["batch3"].Status);
    }

    // tarkov.dev lists every Gunsmith Master part at level 40, but a level-32 player had Part 4 running.
    [Fact]
    public void Level_you_entered_wins_over_a_quest_level_that_contradicts_it()
    {
        var data = Data(Task("gunsmith-master", minLevel: 40), Task("needs35", minLevel: 35), Task("needs30", minLevel: 30));
        var p = Progress(("gunsmith-master", "active"));
        p.Level = 32;

        var tasks = Planner.Tasks(data, p).ToDictionary(t => t.Id);

        Assert.Equal(40, Planner.ComputeFloors(data, p).Level);
        Assert.Equal("locked", tasks["needs35"].Status);
        Assert.Equal("available", tasks["needs30"].Status);
    }

    [Fact]
    public void Availability_respects_prerequisites_level_and_trader_level()
    {
        var data = Data(
            Task("a"),
            Task("b", after: ["a"]),
            Task("high", minLevel: 40),
            Task("ll3", ll: 3));
        var p = Progress(("a", "completed"));
        p.TraderLevels[Prapor] = 2;

        var tasks = Planner.Tasks(data, p).ToDictionary(t => t.Id);

        Assert.Equal("available", tasks["b"].Status);
        Assert.Equal("locked", tasks["high"].Status);
        Assert.Contains("Level 40", tasks["high"].Blockers);
        Assert.Equal("locked", tasks["ll3"].Status);
        Assert.Contains("Prapor LL3", tasks["ll3"].Blockers);
    }

    [Fact]
    public void Unknown_trader_level_is_a_note_not_a_blocker()
    {
        var data = Data(Task("ll3", ll: 3));
        var t = Assert.Single(Planner.Tasks(data, Progress()));
        Assert.Equal("available", t.Status);
        Assert.Contains(t.Notes, n => n.Contains("LL3"));
    }

    [Fact]
    public void Other_faction_tasks_are_hidden_once_faction_is_set()
    {
        var data = Data(Task("usec", faction: "USEC"), Task("bear", faction: "BEAR"));
        var p = Progress();
        p.Faction = "BEAR";
        Assert.Equal(new[] { "bear" }, Planner.Tasks(data, p).Select(t => t.Id));
    }

    [Fact]
    public void Plan_groups_quests_by_map()
    {
        var data = Data(Task("a"), Task("b"));
        var plan = Planner.Build(data, Progress(("a", "active")), "pvp");
        var customs = Assert.Single(plan.Raids);
        Assert.Equal("Customs", customs.MapName);
        Assert.Single(customs.Active);
        Assert.Single(customs.Available);
    }
}
