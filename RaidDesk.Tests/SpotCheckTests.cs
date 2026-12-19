using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Planning;

namespace RaidDesk.Tests;

public class SpotCheckTests
{
    private const string Prapor = "prapor";

    private static ObjectiveZone At(double x, double z, double y = 1) => new("customs", new Vec3(x, y, z), []);

    private static TaskObjective Obj(string id, string type, int count, params ObjectiveZone[] zones) =>
        new(id, id + " text", type, false, count, false, [], ["customs"], zones);

    private static TaskInfo Quest(string id, params TaskObjective[] objectives) => new(
        Id: id, Name: id.ToUpperInvariant(), TraderId: Prapor, MapId: "customs", MinLevel: 1, Faction: "Any",
        Kappa: false, Lightkeeper: false, Xp: 1000, WikiLink: "", TaskRequirements: [], TraderRequirements: [],
        HasUntrackedRequirements: false, Objectives: objectives, UnlocksTraders: []);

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

    private static ModeProgress Running(params string[] ids)
    {
        var p = new ModeProgress();
        foreach (var id in ids) p.Tasks[id] = new TaskProgress { Status = "active", Source = "log" };
        return p;
    }

    private static PlayerPosition Me(double x, double z, double y = 1) => new("customs", x, y, z, 0, DateTimeOffset.Now);

    [Fact]
    public void A_screenshot_on_the_spot_ticks_that_objective_and_nothing_near_it()
    {
        var d = Data(
            Quest("a", Obj("a1", "mark", 1, At(100, 100))),
            Quest("b", Obj("b1", "plantItem", 1, At(108, 100))));   // 8 m away: not touched

        var r = SpotCheck.Check(d, Running("a", "b"), Me(101.5, 100.8));

        Assert.NotNull(r);
        var hit = Assert.Single(r!.Done);
        Assert.Equal("a1", hit.ObjectiveId);
        Assert.Equal(1, hit.After);
        Assert.Empty(r.Choices);
    }

    [Fact]
    public void Near_but_not_on_it_does_nothing()
    {
        var d = Data(Quest("a", Obj("a1", "mark", 1, At(100, 100))));

        Assert.Null(SpotCheck.Check(d, Running("a"), Me(104, 100)));        // 4 m away
        Assert.Null(SpotCheck.Check(d, Running("a"), Me(100, 100, 5)));     // a floor above
    }

    [Fact]
    public void Only_quests_you_are_running_and_only_objectives_done_at_a_place()
    {
        var d = Data(
            Quest("a", Obj("a1", "shoot", 5, At(100, 100))),            // kills in an area: not a place to tick
            Quest("b", Obj("b1", "visit", 1, At(100, 100))));           // not running

        Assert.Null(SpotCheck.Check(d, Running("a"), Me(100, 100)));
    }

    [Fact]
    public void Two_quests_about_as_close_asks_which_instead_of_ticking_both()
    {
        var d = Data(
            Quest("a", Obj("a1", "mark", 1, At(100, 100))),
            Quest("b", Obj("b1", "plantItem", 1, At(101, 100))));

        var r = SpotCheck.Check(d, Running("a", "b"), Me(100.5, 100));

        Assert.NotNull(r);
        Assert.Empty(r!.Done);
        Assert.Equal(2, r.Choices.Length);
    }

    [Fact]
    public void One_quests_locate_and_plant_at_the_same_place_are_both_done()
    {
        var d = Data(Quest("a", Obj("a1", "visit", 1, At(100, 100)), Obj("a2", "plantItem", 1, At(100.5, 100))));

        var r = SpotCheck.Check(d, Running("a"), Me(100.2, 100));

        Assert.Equal(new[] { "a1", "a2" }, r!.Done.Select(h => h.ObjectiveId).Order().ToArray());
    }

    [Fact]
    public void Several_places_for_a_count_count_one_each_and_a_spot_only_once()
    {
        var d = Data(Quest("a", Obj("a1", "mark", 3, At(0, 0), At(50, 0), At(100, 0))));
        var p = Running("a");

        var first = SpotCheck.Check(d, p, Me(0.5, 0))!.Done.Single();
        Assert.Equal((0, 1), (first.Before, first.After));

        p.Objectives["a1"] = 1;
        p.SpotsDone["a1"] = [first.Spot];
        Assert.Null(SpotCheck.Check(d, p, Me(0.5, 0)));                     // same spot again: already counted
        Assert.Equal(2, SpotCheck.Check(d, p, Me(50, 0.4))!.Done.Single().After);
    }

    [Fact]
    public void Hidden_objectives_are_never_ticked()
    {
        var q = Quest("a", Obj("a1", "plantItem", 1, At(100, 100))) with { HiddenObjectives = ["a1"] };

        Assert.Null(SpotCheck.Check(Data(q), Running("a"), Me(100, 100)));
    }

    [Fact]
    public void Anywhere_inside_a_go_to_zone_counts_like_in_game_but_a_mark_needs_its_spot()
    {
        // A 20 x 20 m room to find, and another quest's marker spot in its corner.
        Vec3[] room = [new(0, 0, 0), new(20, 0, 0), new(20, 0, 20), new(0, 0, 20)];
        var d = Data(
            Quest("a", Obj("a1", "visit", 1, new ObjectiveZone("customs", new Vec3(10, 1, 10), room))),
            Quest("b", Obj("b1", "mark", 1, At(18, 18))));

        var r = SpotCheck.Check(d, Running("a", "b"), Me(17.5, 17.5))!;

        Assert.Equal(["a1", "b1"], r.Done.Select(h => h.ObjectiveId).Order());   // in the room, and on the marker
        Assert.Equal(["a1"], SpotCheck.Check(d, Running("a", "b"), Me(3, 3))!.Done.Select(h => h.ObjectiveId));
        Assert.Null(SpotCheck.Check(d, Running("a", "b"), Me(25, 10)));       // outside the room, 15 m from its middle
        Assert.Null(SpotCheck.Check(d, Running("a", "b"), Me(5, 5, 9)));      // the floor above
    }
}
