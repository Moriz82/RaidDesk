using RaidDesk.GameData;
using RaidDesk.Planning;

namespace RaidDesk.Tests;

public class QuestNotesTests
{
    private static ObjectiveZone At(string map, double x, double z) => new(map, new Vec3(x, 1, z), []);

    private static TaskObjective Obj(string id, string type, int count, string[] items, params ObjectiveZone[] zones) =>
        new(id, id + " text", type, false, count, false, items, [.. zones.Select(z => z.MapId).Distinct()], zones);

    private static TaskInfo Quest(string id, TaskObjective[] objectives, FailRule[]? fails = null) => new(
        Id: id, Name: id.ToUpperInvariant(), TraderId: "prapor", MapId: "customs", MinLevel: 1, Faction: "Any",
        Kappa: false, Lightkeeper: false, Xp: 1000, WikiLink: "", TaskRequirements: [], TraderRequirements: [],
        HasUntrackedRequirements: false, Objectives: objectives, UnlocksTraders: [], FailRules: fails);

    private static MapInfo Map(string id, string name) => new(id, name, id, id, "", 180, 35, [], [], [], []);

    private static GameDataSnapshot Data(params TaskInfo[] tasks) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo>(),
        Stations = new Dictionary<string, StationInfo>(),
        Items = new Dictionary<string, ItemInfo>(),
        Maps = new Dictionary<string, MapInfo> { ["customs"] = Map("customs", "Customs"), ["reserve"] = Map("reserve", "Reserve") },
    };

    [Fact]
    public void A_note_can_hide_an_objective_or_only_its_spots_on_one_map()
    {
        var d = Data(Quest("q", [
            Obj("wheels", "mark", 1, ["marker"], At("customs", 1, 1), At("reserve", 2, 2)),
            Obj("decoy", "visit", 1, [], At("customs", 5, 5)),
        ]));
        var notes = new Dictionary<string, QuestNote> { ["q"] = new() { Hide = ["wheels@Customs", "decoy"] } };

        var t = QuestNotes.Apply(d, notes).Tasks["q"];

        var wheels = t.Objectives.Single(o => o.Id == "wheels");
        Assert.Equal(["reserve"], wheels.Zones.Select(z => z.MapId));
        Assert.Equal(["reserve"], wheels.MapIds);
        Assert.True(t.IsHidden("decoy"));
        Assert.False(t.IsHidden("wheels"));
    }

    [Fact]
    public void Photo_picks_take_numbers_or_caption_text_and_a_map_specific_key_wins()
    {
        var images = new[] { new WikiImage("a", "Overview map", null), new WikiImage("b", "Stash behind the bus", null), new WikiImage("c", "Room 203", null) };
        var note = new QuestNote
        {
            Photos = new()
            {
                ["o:0"] = ["#2", "behind the bus", "#9"],   // #9 doesn't exist: skipped
                ["o:0@Night Factory"] = ["#0"],
                ["o:1"] = [],                               // none of the pictures shows it
            },
        };

        Assert.Equal([2, 1], QuestNotes.PhotoPicks(note, "o:0", images, "Factory")!);
        Assert.Equal([0], QuestNotes.PhotoPicks(note, "o:0", images, "Night Factory")!);
        Assert.Equal([], QuestNotes.PhotoPicks(note, "o:1", images)!);
        Assert.Null(QuestNotes.PhotoPicks(note, "o:2", images));
        Assert.Null(QuestNotes.PhotoPicks(null, "o:0", images));
    }

    [Fact]
    public void The_shipped_notes_file_loads_and_covers_hot_wheels()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "GameData", "quest-notes.json");
        var notes = QuestNotes.Load(file);

        Assert.True(notes.Count > 300, $"only {notes.Count} notes in {file}");
        var hot = notes["673f4e956f1b89c7bc0f56ef"];
        Assert.Contains(hot.Warnings!, w => w.Contains("Customs"));
        Assert.All(notes.Values, n => Assert.All(n.HowTo ?? [], s => Assert.InRange(s.Length, 1, 200)));
    }

    [Fact]
    public void An_item_several_objectives_need_is_listed_once_with_the_counts_added()
    {
        var d = Data(Quest("h", [
            Obj("a", "plantItem", 10, ["ammo"], At("customs", 1, 1)),
            Obj("b", "plantItem", 10, ["ammo"], At("customs", 9, 9)),
            Obj("c", "plantItem", 1, ["flash"], At("customs", 20, 20)),
        ]));

        var s = QuestGuide.For(d, d.Tasks["h"]);

        Assert.Equal(2, s.Bring.Length);
        var ammo = s.Bring.Single(b => b.Id == "ammo");
        Assert.Equal(20, ammo.Count);
        Assert.Equal("a text (+1 more)", ammo.For);
    }

    [Fact]
    public void A_note_replaces_what_to_bring_adds_keys_and_drops_a_wrong_condition()
    {
        static ItemInfo Item(string id, string name) => new(id, name, name, 1, 1, null, null, 1, 0, null, 0, null, "", []);
        var q = Data(Quest("h", [
            Obj("plant", "plantItem", 3, ["kite"], At("customs", 1, 1)),
            Obj("kill", "shoot", 5, [], At("customs", 1, 1)) with { Needs = ObjectiveNeeds.None with { Distance = ">= 40 m" } },
        ]));
        var d = new GameDataSnapshot
        {
            Mode = q.Mode, FetchedAt = q.FetchedAt, Tasks = q.Tasks, Traders = q.Traders, Stations = q.Stations, Maps = q.Maps,
            Items = new Dictionary<string, ItemInfo> { ["kite"] = Item("kite", "Gunpowder \"Kite\""), ["key"] = Item("key", "Dorm room 314 marked key") },
        };
        var note = new QuestNote
        {
            Bring = [new() { Item = "Gunpowder \"Kite\"", Count = 3, Label = "Gunpowder (Kite, Hawk or Eagle)" }],
            Keys = [new() { Item = "Dorm room 314 marked key", Map = "Customs" }, new() { Item = "No such key" }],
            ConditionsOff = ["kill"],
        };

        var s = QuestGuide.For(d, d.Tasks["h"], note: note);

        var kite = Assert.Single(s.Bring);
        Assert.Equal(("kite", "Gunpowder (Kite, Hawk or Eagle)", 3), (kite.Id, kite.Name, kite.Count));
        Assert.Equal("key", Assert.Single(s.Keys).Id);
        Assert.Empty(s.Conditions);
        Assert.Empty(QuestGuide.For(d, d.Tasks["h"], mapIds: new HashSet<string> { "reserve" }, note: note).Keys);
    }

    [Fact]
    public void Killing_a_boss_fails_it_does_not_say_boss_guards_when_the_list_is_bosses()
    {
        var bosses = new[] { "bossBoar", "bossBully", "bossGluhar", "bossKilla", "bossKnight", "bossKojaniy", "bossKolontay",
            "bossSanitar", "bossTagilla", "bossZryachiy", "followerBigPipe", "followerBirdEye", "bossPartisan" };
        var rule = new FailRule("f", "shoot", [], [], ObjectiveNeeds.None with { Targets = bosses }, []);

        var text = QuestGuide.FailText(Data(), rule);

        Assert.Equal("Fails if you kill any boss", text);
    }

    [Fact]
    public void Gear_for_different_slots_is_all_needed_and_for_one_slot_is_any_one()
    {
        static ItemInfo Gear(string id, string name, params string[] types) => new(id, name, name, 1, 1, null, null, 1, 0, null, 0, null, "", types);
        var q = Data();
        var d = new GameDataSnapshot
        {
            Mode = q.Mode, FetchedAt = q.FetchedAt, Tasks = q.Tasks, Traders = q.Traders, Stations = q.Stations, Maps = q.Maps,
            Items = new Dictionary<string, ItemInfo>
            {
                ["beanie"] = Gear("beanie", "Bomber beanie", "wearable"), ["shades"] = Gear("shades", "RayBench sunglasses", "glasses"),
                ["comtac"] = Gear("comtac", "ComTac", "headphones"), ["sordin"] = Gear("sordin", "Sordin", "headphones"),
            },
        };

        Assert.Equal("Wear Bomber beanie and RayBench sunglasses", QuestGuide.WearText(d, [["beanie"], ["shades"]]));
        Assert.Equal("Wear one of: ComTac or Sordin", QuestGuide.WearText(d, [["comtac"], ["sordin"]]));
    }

    [Theory]
    [InlineData("Marking any truck wheels on Customs fails this quest.", true)]
    [InlineData("Dying or leaving the raid failed it for many players.", true)]
    [InlineData("PMC kills outside the marked areas don't count.", false)]
    [InlineData("The fireplace is on the second floor.", false)]
    public void Warnings_about_failing_the_quest_are_told_apart_from_tips(string text, bool fails) =>
        Assert.Equal(fails, QuestNotes.SaysFail(text));

    [Fact]
    public void A_short_kill_list_is_named()
    {
        var rule = new FailRule("f", "shoot", [], [], ObjectiveNeeds.None with { Targets = ["bossKolontay", "bossBoar"] }, []);

        Assert.Equal("Fails if you kill Kollontay or Kaban", QuestGuide.FailText(Data(), rule));
    }
}
