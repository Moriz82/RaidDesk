using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Planning;
using RaidDesk.Stash;

namespace RaidDesk.Tests;

public class ChoicesHideoutStashTests
{
    private const string Prapor = "prapor";

    private static ItemInfo Item(string id, long price = 10_000) =>
        new(id, id.ToUpperInvariant(), id, 1, 1, price, price, price / 2, 15, Prapor, price / 2, null, "", ["barter"]);

    private static TaskInfo Task(string id, TaskRequirement[]? needs = null, TaskRequirement[]? failsWhen = null, bool kappa = false, TaskObjective[]? objectives = null) => new(
        id, id.ToUpperInvariant(), Prapor, "customs", 1, "Any", kappa, false, 1000, "",
        needs ?? [], [], false,
        objectives ?? [new TaskObjective(id + "-o", "do it", "visit", false, 1, false, [], ["customs"], [])], [],
        FailConditions: failsWhen ?? [],
        Rewards: new TaskRewards([new ItemCount("ledx", 1)], [new StandingChange(Prapor, 0.02)], 1, 0, [], []));

    private static GameDataSnapshot Data(TaskInfo[] tasks, StationInfo[]? stations = null) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo> { [Prapor] = new(Prapor, "Prapor", "prapor", "", []) },
        Stations = (stations ?? []).ToDictionary(s => s.Id),
        Items = new[] { Item("ledx", 500_000), Item("bolts"), Item("salewa") }.ToDictionary(i => i.Id),
        Maps = new Dictionary<string, MapInfo>(),
    };

    private static TaskRequirement Done(string id) => new(id, ["complete"]);

    // ---------- quest choices ----------

    [Fact]
    public void Quests_that_fail_each_other_form_one_choice_with_what_each_side_closes()
    {
        var data = Data(
        [
            Task("a", failsWhen: [Done("b")]),
            Task("b", failsWhen: [Done("a")]),
            Task("after-b", needs: [Done("b")], kappa: true),
            Task("after-after-b", needs: [Done("after-b")]),
            Task("if-b-failed", needs: [new TaskRequirement("b", ["failed"])]),
            Task("unrelated"),
        ]);
        var p = new ModeProgress();
        p.Tasks["a"] = new TaskProgress { Status = "active", Source = "log" };

        var view = Choices.Build(data, p);

        var choice = Assert.Single(view.Choices);
        Assert.Equal("a", choice.Picked); // started counts as the side you're on
        var a = choice.Options.Single(o => o.TaskId == "a");
        Assert.Equal(3, a.ClosesCount);                     // b, after-b, after-after-b
        Assert.True(a.ClosesKappa);
        Assert.Contains("IF-B-FAILED", a.Opens);            // needs b failed, which picking a causes
        Assert.Contains(a.Rewards, r => r.Contains("LEDX"));
        var b = choice.Options.Single(o => o.TaskId == "b");
        Assert.Equal(1, b.ClosesCount);
        Assert.False(b.ClosesKappa);
    }

    // ---------- Hideout ----------

    [Fact]
    public void Hideout_view_marks_requirements_and_counts_what_you_have()
    {
        var gen = new StationInfo("gen", "Generator", "generator", "",
        [
            new HideoutLevel(1, 600, [new ItemRequirement("bolts", 2, false)], [], [], []),
            new HideoutLevel(2, 3600, [new ItemRequirement("ledx", 1, true)], [new StationRequirement("vents", 1)], [new TraderRequirement(Prapor, "level", ">=", 2)], ["Endurance 2"]),
        ]);
        var vents = new StationInfo("vents", "Vents", "vents", "", [new HideoutLevel(1, 0, [], [], [], [])]);
        var data = Data([], [gen, vents]);
        var p = new ModeProgress();
        p.Hideout["gen"] = 1;
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["ledx"] = 1 } };

        var views = Planner.Hideout(data, p, stash).ToDictionary(v => v.Id);

        var g = views["gen"];
        Assert.Equal(2, g.Next!.Level);
        Assert.False(g.Ready);                                              // Vents isn't built
        Assert.Contains(g.Next.Requirements, r => r.Text == "Vents level 1" && r.Met == false);
        Assert.Contains(g.Next.Requirements, r => r.Text == "Prapor LL2" && r.Met == null); // LL not set: unknown
        Assert.Contains(g.Next.Requirements, r => r.Text.StartsWith("Skill") && r.Met == null);
        Assert.Equal(1, g.Next.Items.Single().Have);
        Assert.True(views["vents"].Ready);
    }

    // ---------- locks ----------

    [Fact]
    public void Locked_items_are_never_suggested_for_selling()
    {
        var data = Data([Task("x")]);
        var p = new ModeProgress();
        p.Keep["ledx"] = 1;
        p.Keep["bolts"] = 2;
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["ledx"] = 1, ["bolts"] = 5 } };

        var plan = Planner.Build(data, p, "pvp", stash);

        var ledx = plan.Stash!.Rows.Single(r => r.ItemId == "ledx");
        Assert.Equal("keep", ledx.Bucket);
        Assert.Equal(0, ledx.Spare);
        var bolts = plan.Stash.Rows.Single(r => r.ItemId == "bolts");
        Assert.Equal("sell", bolts.Bucket);
        Assert.Equal(3, bolts.Spare);
        Assert.Equal(bolts.SellPrice * 3, plan.Stash.SellTotal);
    }

    [Fact]
    public void Story_items_count_as_needed_later()
    {
        var data = Data([Task("x")]);
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["ledx"] = 2 } };

        var plan = Planner.Build(data, new ModeProgress(), "pvp", stash, [new ExtraNeed("ledx", 1, "Story: The Ticket")]);

        var ledx = plan.Stash!.Rows.Single(r => r.ItemId == "ledx");
        Assert.Equal("later", ledx.Bucket);
        Assert.Contains("Story: The Ticket", ledx.For);
        Assert.Equal(1, ledx.Spare);
    }

    [Fact]
    public void Story_items_follow_the_chosen_ending_and_decisions()
    {
        var doc = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""
            {"chapters": [{"id": "ticket", "name": "The Ticket", "items": [
                {"name": "LEDX", "count": 1},
                {"name": "Bolts", "count": 5, "endings": ["debtor"]},
                {"name": "Salewa", "count": 3, "when": {"decision": "case", "options": ["prapor"], "ifUnknown": true}},
                {"name": "Bolts", "count": 7, "when": {"decision": "case", "options": ["kept"]}},
                {"name": "Bolts", "count": 9, "when": {"decision": "kerman", "options": ["accept"]}}
            ],
             "optionalFor": ["debtor"]}],
             "endings": [{"id": "savior", "choices": [{"decision": "kerman", "option": "accept"}],
                          "items": [{"name": "Not a real item", "count": 1}, {"name": "ledx", "count": 1}]}]}
            """)!;
        var story = new StoryData(doc);
        var data = Data([Task("x")]);
        var p = new ModeProgress();
        p.Story.Ending = "savior";

        var items = story.ItemsFor(data, p);
        // Bolts x5 are Debtor-only; x7 depend on an unmarked decision; x9 follow Savior's planned "accept".
        Assert.Equal(["LEDX", "SALEWA", "BOLTS", "Not a real item"], items.Select(i => i.Name));
        Assert.Equal(9, items.Single(i => i.Name == "BOLTS").Count);
        Assert.Null(items.Single(i => i.Name == "Not a real item").ItemId);
        Assert.Equal("The Ticket, Savior ending", items.Single(i => i.Name == "LEDX").For); // listed twice, one hand-in

        p.Story.Decisions["case"] = "kept";
        p.Story.Decisions["kerman"] = "refuse";                                      // what you did beats the plan
        items = story.ItemsFor(data, p);
        Assert.DoesNotContain(items, i => i.Name == "SALEWA");                       // only if the case went to Prapor
        Assert.Equal(7, items.Single(i => i.Name == "BOLTS").Count);

        var needs = story.NeedsFor(data, p);
        Assert.DoesNotContain(needs, n => n.ItemId == null);                         // unmatched names aren't reserved

        p.Story.Ending = "debtor";                                                   // chapter is optional for Debtor
        Assert.Empty(story.ItemsFor(data, p));
    }

    // ---------- stash: overlapping screenshots ----------

    private static StashHit Hit(string id, double x, double y) => new(id, 1, id, false, x, y);

    [Fact]
    public void Scrolled_screenshot_only_adds_the_new_rows()
    {
        const double cell = 84;
        var first = new[] { Hit("a", 1600, 200), Hit("b", 1684, 200), Hit("c", 1600, 284), Hit("d", 1684, 284), Hit("e", 1600, 368) };
        // Scrolled down two rows: c, d and e moved up by 168 px; f and g are new.
        var second = new[] { Hit("c", 1600, 116), Hit("d", 1684, 116), Hit("e", 1600, 200), Hit("f", 1600, 452), Hit("g", 1684, 452) };

        var fresh = StashMatcher.NewOnly([first], second, cell);

        Assert.Equal(["f", "g"], fresh.Select(h => h.ItemId).Order().ToArray());
    }

    [Fact]
    public void Window_left_open_is_counted_once_but_a_new_window_counts()
    {
        const double cell = 84;
        var window = new[] { Hit("salewa", 400, 300), Hit("salewa", 484, 300), Hit("bolts", 400, 384) };
        var first = window.Append(Hit("a", 1600, 200)).ToArray();
        var second = window.Append(Hit("z", 1600, 200)).Append(Hit("salewa", 1700, 500)).ToArray();

        var fresh = StashMatcher.NewOnly([first], second, cell);

        Assert.Equal(2, fresh.Count); // "z" and the other Salewa
        Assert.Contains(fresh, h => h.ItemId == "z");
        Assert.Contains(fresh, h => h.ItemId == "salewa" && h.X == 1700);
    }

    [Fact]
    public void Screenshots_without_overlap_add_everything()
    {
        var first = new[] { Hit("a", 1600, 200), Hit("b", 1684, 200) };
        var second = new[] { Hit("a", 1600, 900), Hit("c", 1684, 900) }; // one shared item is not enough to call it a scroll

        Assert.Equal(2, StashMatcher.NewOnly([first], second, 84).Count);
    }
}
