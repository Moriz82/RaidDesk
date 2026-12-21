using System.Text.Json.Nodes;
using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Planning;

namespace RaidDesk.Tests;

public class RaidPlannerTests
{
    private static TaskObjective Visit(string id, double x = 0, string map = "customs", int count = 1, string type = "visit") =>
        new(id, "do " + id, type, false, count, false, [], [map], [new ObjectiveZone(map, new Vec3(x, 0, 0), [])]);

    private static TaskInfo Quest(string id, params TaskObjective[] objectives) => new(
        id, id, "prapor", null, 1, "Any", false, false, 0, "", [], [], false,
        objectives.Length > 0 ? objectives : [Visit(id + "-o")], []);

    private static MapInfo Map(string id, string name) =>
        new(id, name, id, id, id, 0, 40, [new MapMarker("Exit", "pmc", default, [])], [], [], []);

    private static GameDataSnapshot Data(params TaskInfo[] tasks) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo> { ["prapor"] = new("prapor", "Prapor", "prapor", "", []) },
        Stations = new Dictionary<string, StationInfo>(),
        Items = new Dictionary<string, ItemInfo>(),
        Maps = new Dictionary<string, MapInfo>
        {
            ["customs"] = Map("customs", "Customs"),
            ["woods"] = Map("woods", "Woods"),
            ["gz"] = Map("gz", "Ground Zero"),
            ["gz21"] = Map("gz21", "Ground Zero 21+"),
        },
    };

    private static ModeProgress Running(params TaskInfo[] tasks)
    {
        var p = new ModeProgress { Level = 30 };
        foreach (var t in tasks) p.Tasks[t.Id] = new TaskProgress { Status = "active", Source = "log" };
        return p;
    }

    private static RaidSuggestion Customs(TaskInfo[] tasks, RaidGoal goal = RaidGoal.Quick, IReadOnlyDictionary<string, int>? stash = null) =>
        RaidPlanner.Suggest(Data(tasks), Running(tasks), goal, stash).Single(m => m.MapName == "Customs");

    [Fact]
    public void Picks_at_most_six()
    {
        var tasks = Enumerable.Range(0, 10).Select(i => Quest("q" + i)).ToArray();
        var s = Customs(tasks);
        Assert.Equal(6, s.Picks.Length);
        Assert.Equal(4, s.Others.Length);
    }

    [Fact]
    public void Fewer_than_three_are_not_padded()
    {
        TaskInfo[] tasks = [Quest("here"), Quest("elsewhere", Visit("w", map: "woods"))];
        var s = Customs(tasks);
        Assert.Equal(["here"], s.Picks.Select(x => x.TaskId));
        Assert.Empty(s.Others);
    }

    [Fact]
    public void Quest_you_can_finish_beats_one_you_cannot()
    {
        TaskInfo[] tasks = [Quest("two-maps", Visit("a"), Visit("b", map: "woods")), Quest("one-map", Visit("c"))];
        var s = Customs(tasks);
        Assert.Equal("one-map", s.Picks[0].TaskId);
        Assert.True(s.Picks[0].Finishes);
        Assert.False(s.Picks.Single(x => x.TaskId == "two-maps").Finishes);
    }

    [Fact]
    public void Close_quests_are_picked_together()
    {
        // Six near each other, plus one just as good on the far side of the map.
        var near = Enumerable.Range(0, 6).Select(i => Quest("near" + i, Visit("n" + i, x: i * 10))).ToArray();
        TaskInfo[] tasks = [.. near, Quest("far", Visit("f", x: 5000))];
        var s = Customs(tasks);
        Assert.DoesNotContain("far", s.Picks.Select(x => x.TaskId));
    }

    [Fact]
    public void Kappa_goal_prefers_quests_that_lead_to_kappa()
    {
        TaskInfo[] tasks =
        [
            Quest("plain"),
            Quest("leads"),
            Quest("kappa") with { Kappa = true, MinLevel = 60, TaskRequirements = [new TaskRequirement("leads", ["complete"])] },
        ];
        var p = Running(tasks[0], tasks[1]);
        var s = RaidPlanner.Suggest(Data(tasks), p, RaidGoal.Kappa).Single(m => m.MapName == "Customs");
        Assert.Equal("leads", s.Picks[0].TaskId);
        Assert.Contains(s.Picks[0].Why, w => w.Contains("Kappa"));
    }

    [Fact]
    public void Missing_key_lowers_a_quest_only_with_a_scan()
    {
        TaskInfo[] tasks = [Quest("locked") with { Keys = [new NeededKeys("customs", ["key1"])] }];
        var unscanned = Customs(tasks).Picks[0];
        var without = Customs(tasks, stash: new Dictionary<string, int>()).Picks[0];
        var with = Customs(tasks, stash: new Dictionary<string, int> { ["key1"] = 1 }).Picks[0];
        Assert.Empty(unscanned.MissingKeys);
        Assert.Equal(["key1"], without.MissingKeys);
        Assert.Equal(unscanned.Score, with.Score);
        Assert.True(without.Score < with.Score);
    }

    [Fact]
    public void Quests_that_fail_each_other_are_not_both_picked()
    {
        TaskInfo[] tasks =
        [
            Quest("left") with { FailConditions = [new TaskRequirement("right", ["complete"])] },
            Quest("right"),
        ];
        var s = Customs(tasks);
        Assert.Single(s.Picks);
        Assert.Single(s.Others);
    }

    [Fact]
    public void Hand_in_only_quests_are_not_raid_work()
    {
        TaskInfo[] tasks = [Quest("handin", Visit("h", type: "giveItem"))];
        Assert.DoesNotContain(RaidPlanner.Suggest(Data(tasks), Running(tasks), RaidGoal.Quick), m => m.MapName == "Customs");
    }

    [Fact]
    public void Ground_zero_version_follows_your_level()
    {
        TaskInfo[] tasks = [Quest("a", Visit("a1", map: "gz")), Quest("b", Visit("b1", map: "gz21"))];
        var p = Running(tasks);
        Assert.Equal(["Ground Zero 21+"], RaidPlanner.Suggest(Data(tasks), p, RaidGoal.Quick).Where(m => m.Raidable).Select(m => m.MapName));
        p.Level = 10;
        Assert.Equal(["Ground Zero"], RaidPlanner.Suggest(Data(tasks), p, RaidGoal.Quick).Where(m => m.Raidable).Select(m => m.MapName));
    }

    private static StoryData Story() => new((JsonObject)JsonNode.Parse("""
        {
          "chapters": [
            { "id": "c1", "name": "First", "endings": ["savior"], "maps": ["Woods"], "objectives": ["Finish Helping Hand first"] },
            { "id": "c2", "name": "Second", "endings": ["fallen"], "maps": ["Customs"], "objectives": ["Do Fallen Work"] }
          ],
          "endings": [
            { "id": "savior", "requirements": ["Needs 'Protect the Sky'", "Do NOT complete Skier's 'Choose Your Friends Wisely'"] },
            { "id": "fallen", "requirements": [] }
          ]
        }
        """)!);

    private static readonly TaskInfo[] StoryTasks =
        [Quest("Helping Hand"), Quest("Protect the Sky"), Quest("Choose Your Friends Wisely"), Quest("Fallen Work")];

    [Fact]
    public void Story_focus_skips_quests_you_must_not_do()
    {
        var p = Running(StoryTasks);
        p.Story.Ending = "savior";
        var f = Story().FocusFor(Data(StoryTasks), p);
        Assert.Equal(["Helping Hand", "Protect the Sky"], f.TaskIds.Order());
        Assert.Equal(["Woods"], f.MapNames);
    }

    [Fact]
    public void Story_focus_without_an_ending_works()
    {
        var f = Story().FocusFor(Data(StoryTasks), Running(StoryTasks));
        Assert.Contains("Helping Hand", f.TaskIds);
        Assert.Contains("Fallen Work", f.TaskIds);
        Assert.DoesNotContain("Choose Your Friends Wisely", f.TaskIds);
    }
    [Fact]
    public void Maps_not_suggested_still_list_their_quests()
    {
        TaskInfo[] tasks = [Quest("a", Visit("a1", map: "gz")), Quest("b", Visit("b1", map: "gz21")), Quest("c", Visit("c1", map: "dark"))];
        var d = Data(tasks);
        ((Dictionary<string, MapInfo>)d.Maps)["dark"] = Map("dark", "The Lab (Dark)") with { Extracts = [] };
        var maps = RaidPlanner.Suggest(d, Running(tasks), RaidGoal.Quick);
        Assert.Equal(["Ground Zero 21+"], maps.Where(m => m.Raidable).Select(m => m.MapName));
        Assert.Equal(["a"], maps.Single(m => m.MapName == "Ground Zero").Picks.Select(x => x.TaskId));
        Assert.Equal(["c"], maps.Single(m => m.MapName == "The Lab (Dark)").Picks.Select(x => x.TaskId));
        Assert.True(maps[0].Raidable);
    }

    [Theory]
    [InlineData(RaidGoal.Quick)]
    [InlineData(RaidGoal.Story)]
    public void Quests_your_ending_rules_out_are_never_picked(RaidGoal goal)
    {
        var p = Running(StoryTasks);
        p.Story.Ending = "savior";
        var d = Data(StoryTasks);
        var s = RaidPlanner.Suggest(d, p, goal, story: Story().FocusFor(d, p)).Single(m => m.MapName == "Customs");
        Assert.DoesNotContain("Choose Your Friends Wisely", s.Picks.Select(x => x.TaskId));
        Assert.Contains(s.Others.Single(x => x.TaskId == "Choose Your Friends Wisely").Why, w => w.Contains("ending"));
    }
}
