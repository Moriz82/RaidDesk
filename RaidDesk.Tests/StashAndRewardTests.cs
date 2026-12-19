using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Logs;
using RaidDesk.Planning;
using RaidDesk.Stash;

namespace RaidDesk.Tests;

public class StashAndRewardTests
{
    // ---------- logs: quest messages and their reward items (format copied from a real 1.3.5 log, ids replaced) ----------

    [Fact]
    public void Header_without_time_zone_is_read_as_local_time()
    {
        Assert.True(LogParser.TryParseHeader("2026-12-18 14:05:57.484|1.3.5.1.49322|Info|push-notifications|Got notification | ChatMessageReceived", out var at, out var msg));
        Assert.Equal(new DateTime(2026, 12, 18, 14, 5, 57, 484), at.DateTime);
        Assert.StartsWith("1.3.5.1.49322|Info|push-notifications|Got notification", msg);
    }

    [Fact]
    public void Quest_finished_message_carries_its_reward_items()
    {
        const string json = """
        {
          "type": "new_message",
          "dialogId": "skier",
          "message": {
            "type": 12,
            "templateId": "5a0327ba86f77456b9154236 successMessageText",
            "items": {
              "stash": "S",
              "data": [
                { "_id": "a", "_tpl": "5696686a4bdc2da3298b456a", "upd": { "StackObjectsCount": 580 }, "parentId": "S", "slotId": "main" },
                { "_id": "b", "_tpl": "gun", "parentId": "S", "slotId": "main" },
                { "_id": "c", "_tpl": "gun-mod", "parentId": "b", "slotId": "mod_scope" }
              ]
            },
            "hasRewards": true
          }
        }
        """;
        var entry = new LogEntry(DateTimeOffset.Now, "1.3.5.1.49322|Info|push-notifications|Got notification | ChatMessageReceived", json);
        var ev = Assert.IsType<TaskChangedEvent>(Assert.Single(LogParser.Parse(entry)));

        Assert.Equal("5a0327ba86f77456b9154236", ev.TaskId);
        Assert.Equal(TaskChange.Completed, ev.Change);
        Assert.Equal("skier", ev.TraderId);
        Assert.Equal(2, ev.Items.Length); // the scope is part of the gun, not a separate reward
        Assert.Contains(new ItemStack("5696686a4bdc2da3298b456a", 580), ev.Items);
        Assert.Contains(new ItemStack("gun", 1), ev.Items);
    }

    // ---------- stash: reading item names off a screenshot ----------

    private static ItemInfo Item(string id, string shortName, int stack = 1, string[]? types = null) =>
        new(id, shortName + " full name", shortName, 1, 1, 10_000, 9_000, 5_000, 15, "prapor", 4_000, null, "", types ?? ["barter"], stack);

    private static readonly ItemInfo[] Catalog =
    [
        Item("salewa", "Salewa"),
        Item("gasan", "Gas an."),
        Item("mparts", "M.parts"),
        Item("ps", "PS", stack: 60, types: ["ammo"]),
        Item("ledx", "LEDX"),
        Item("tushonka", "Tushonka"),
    ];

    private static OcrWord W(string text, double x, double y, double w = 40, double h = 13) => new(text, x, y, w, h);

    [Fact]
    public void Matcher_counts_names_joins_two_word_names_and_reads_stack_counts()
    {
        const double cell = 84; // 1440p
        var page = new OcrPage(2560, 1440,
        [
            new OcrLine([W("Salewa", 1537, 203), W("Bolts", 1635, 203), W("M.parts", 1704, 202)]),
            new OcrLine([W("Gas", 1874, 203, 22), W("an.", 1899, 204, 16), W("LEDX", 1970, 202)]),
            new OcrLine([W("Salewa", 1537, 203 + cell)]),
            new OcrLine([W("PS", 1560, 456, 16)]),
            new OcrLine([W("60", 1562, 520, 16)]),
            new OcrLine([W("STASH", 1504, 152)]),
            new OcrLine([W("Tushenka", 1600, 300)]), // one OCR slip
        ]);

        var match = StashMatcher.Match(page, new ShortNameIndex(Catalog), new HashSet<string>());

        Assert.Equal(2, match.Items["salewa"]);
        Assert.Equal(1, match.Items["gasan"]);
        Assert.Equal(1, match.Items["mparts"]);
        Assert.Equal(1, match.Items["ledx"]);
        Assert.Equal(60, match.Items["ps"]);
        Assert.Equal(1, match.Items["tushonka"]);
        Assert.Contains("Bolts", match.Unmatched); // not in this catalog
        Assert.Equal(6, match.Items.Count);
    }

    // Misreads seen on a real 1440p stash screenshot (1.3.5): slashed zeros, RGO-5, FV4Ø, F-1 only at some zooms.
    private static readonly ItemInfo[] Grenades =
    [
        Item("rgd5", "RGD-5"), Item("f1", "F-1"), Item("v40", "V40"), Item("m7290", "M7290"), Item("ms2000", "MS2000"), Item("m67", "M67"),
    ];

    [Fact]
    public void Matcher_reads_slashed_zeros_and_short_look_alike_misreads()
    {
        var page = new OcrPage(2560, 1440,
        [
            new OcrLine([W("MS2ØØØ", 100, 100)]),
            new OcrLine([W("RGO-5", 100, 200)]),
            new OcrLine([W("FV4Ø", 100, 300)]),
            new OcrLine([W("M729Ø", 100, 400)]),
        ]);

        var match = StashMatcher.Match(page, new ShortNameIndex(Grenades), new HashSet<string>());

        Assert.Equal(1, match.Items["ms2000"]);
        Assert.Equal(1, match.Items["rgd5"]);
        Assert.Equal(1, match.Items["v40"]);
        Assert.Equal(1, match.Items["m7290"]);
        Assert.False(match.Hits.Single(h => h.ItemId == "ms2000").Fuzzy);
        Assert.True(match.Hits.Single(h => h.ItemId == "rgd5").Fuzzy);
    }

    [Fact]
    public void Zoom_passes_are_combined_by_position_so_each_label_counts_once()
    {
        // Pass 1 reads the top row and misses the F-1s; pass 2 reads the F-1s but turns the M67s into junk.
        var pass1 = new OcrPage(2560, 1440,
        [
            new OcrLine([W("RGD-5", 750, 764), W("RGD-5", 834, 764)]),
            new OcrLine([W("uuuuuua", 750, 848, 160)]),
            new OcrLine([W("M67", 750, 932), W("M67", 834, 932)]),
        ]);
        var pass2 = new OcrPage(2560, 1440,
        [
            new OcrLine([W("RGD-5", 752, 765), W("RGO-5", 835, 764)]),
            new OcrLine([W("F-1", 765, 849, 26), W("F-1", 849, 848, 26)]),
            new OcrLine([W("auoooooo", 750, 932, 160)]),
        ]);

        var match = StashMatcher.MatchPasses([pass1, pass2], new ShortNameIndex(Grenades), new HashSet<string>());

        Assert.Equal(2, match.Items["rgd5"]);  // seen by both passes: counted once per spot
        Assert.Equal(2, match.Items["f1"]);    // only pass 2 saw them
        Assert.Equal(2, match.Items["m67"]);   // only pass 1 saw them
        Assert.Equal(6, match.Hits.Count);
    }

    [Fact]
    public void Junk_rows_get_a_second_look_and_the_strip_readings_are_counted()
    {
        // Real 1440p reading: six F-1 labels came back as one 584 px wide, 80 px tall word.
        var full = new OcrPage(2560, 1440,
        [
            new OcrLine([W("uuuuuua", 800, 848, 584, 80)]),
            new OcrLine([W("RGD-5", 752, 848, 45, 12)]),
            new OcrLine([W("Holodilnick", 48, 734, 80, 11)]),
        ]);
        var strip = Assert.Single(StashMatcher.JunkStrips([full]));
        Assert.InRange(strip.Y, 830, 848);
        Assert.InRange(strip.H, 30, 40);
        Assert.True(strip.X <= 752 && strip.Right >= 1384);

        // The same strip read alone, enlarged.
        var closer = new OcrPage(2560, 1440,
            [new OcrLine([W("RGD-5", 836, 848, 45, 12), .. new[] { 945, 1029, 1113, 1197, 1281, 1365 }.Select(x => W("F-1", x, 848, 26, 12))])]);
        var match = StashMatcher.MatchPasses([full, closer], new ShortNameIndex(Grenades), new HashSet<string>());

        Assert.Equal(6, match.Items["f1"]);
        Assert.Equal(2, match.Items["rgd5"]);
    }

    // Things seen on real 1440p character-screen screenshots (1.3.5) that are not stash items.
    [Fact]
    public void Matcher_skips_tabs_slot_headings_stat_numbers_money_and_window_titles()
    {
        var catalog = new[]
        {
            Item("wallet", "Wallet", types: ["container"]),
            Item("v40", "V40"),
            Item("rub", "RUB", stack: 500_000) with { Id = "5449016a4bdc2d6f028b456f" },
            Item("gear", "Gear"), Item("hideout", "Hideout"), Item("sling", "Sling"), Item("a12", "A1200"), Item("kukri", "M48 Kukri"),
        };
        var page = new OcrPage(2560, 1440,
        [
            new OcrLine([W("R'", 280, 24, 10, 16), W("GEAR", 292, 24, 50, 16)]),     // tab bar
            new OcrLine([W("ON", 92, 646, 20, 14.5), W("SLING", 124, 646, 50, 14.5)]), // slot heading
            new OcrLine([W("A", 380, 1184, 10, 13), W("12.ØØ", 392, 1184, 40, 13)]),  // health regen number
            new OcrLine([W("M48", 870, 1370, 30, 11), W("Kukri", 902, 1370, 40, 11)]), // quick-use bar
            new OcrLine([W("O", 320, 1404, 12, 16), W("HIDEOUT", 334, 1404, 60, 16)]), // menu bar
            new OcrLine([W("RUB", 1440, 569, 30, 11)]), new OcrLine([W("823", 1480, 630, 30, 11)]),
            new OcrLine([W("Wallet", 1236, 624, 55, 14.5)]),                           // open window's title
            new OcrLine([W("Wallet", 2396, 446, 45, 11)]),                             // a wallet in the stash
            new OcrLine([W("FV4Ø", 1000, 1100, 40, 17.5)]),                            // tall but not openable
        ]);

        var match = StashMatcher.Match(page, new ShortNameIndex(catalog), new HashSet<string>());

        Assert.Equal(new[] { "v40", "wallet" }, match.Items.Keys.Order().ToArray());
        Assert.Equal(1, match.Items["wallet"]);
        Assert.Equal(1, match.Items["v40"]);
    }

    [Fact]
    public void Only_screens_with_the_sort_table_button_are_read_as_stash()
    {
        var stash = new OcrPage(2560, 1440, [new OcrLine([W("Q", 1694, 78), W("SEARCH", 1722, 83)]), new OcrLine([W("SORT", 1888, 84), W("TABLE", 1930, 83)])]);
        var skills = new OcrPage(2560, 1440, [new OcrLine([W("SKILLS", 1039, 27)]), new OcrLine([W("Endurance", 400, 300)])]);
        var stats = new OcrPage(2560, 1440, [new OcrLine([W("OVERALL", 1141, 93)]), new OcrLine([W("Raids", 1016, 263)])]);

        Assert.True(StashMatcher.IsStashScreen([skills, stash]));
        Assert.False(StashMatcher.IsStashScreen([skills]));
        Assert.False(StashMatcher.IsStashScreen([stats, stats]));
    }

    // Words as Windows OCR read a real 1440p Tasks-tab screenshot (1.3.5), Regulated Materials open.
    [Fact]
    public void Tasks_screen_rows_statuses_story_chapters_and_objective_counts_are_read()
    {
        TaskInfo Quest(string id, string name, params TaskObjective[] objectives) => new(
            id, name, Prapor, null, 1, "Any", false, false, 1000, "", [], [], false, objectives, []);
        var battery = new TaskObjective("bat", "Find the item in raid: 6-STEN-140-M military battery", "findItem", false, 1, true, [], [], []);
        var giveBattery = new TaskObjective("bat-give", "Hand over the item", "giveItem", false, 1, true, [], [], []);
        var shells = new TaskObjective("ofz", "Find the item in raid: OFZ 30x165mm shell", "findItem", false, 3, true, [], [], []);
        var giveShells = new TaskObjective("ofz-give", "Hand over the items", "giveItem", false, 3, true, [], [], []);
        var tasks = new[]
        {
            Quest("viewership", "Provide Viewership"),
            Quest("regulated", "Regulated Materials", battery, giveBattery, shells, giveShells),
            Quest("club", "Private Club"),
        };
        var header = new OcrLine[]
        {
            new([W("Trader", 87, 156, 50, 16.5)]), new([W("Type", 210, 156)]), new([W("Class", 282, 156, 48, 16.5)]),
            new([W("Task", 665, 156)]), new([W("Location", 1083, 156, 70, 16.5)]), new([W("Status", 1290, 156, 55, 16.5)]),
            new([W("Progress", 1514, 156, 80, 20)]),
        };
        var pass1 = new OcrPage(2560, 1440,
        [
            .. header,
            new([W("YllVdl-e", 364, 187, 70, 11), W("CIUU", 440, 187, 40, 11)]), new([W("dCi-lVe!", 1284, 187, 60, 11)]), // row cut off at the top
            new([W("Provide", 364, 317, 70, 18.5), W("Viewership", 440, 317, 100, 18.5)]), new([W("Customs", 1073, 317, 80, 18.5)]), new([W("activel", 1284, 317, 60, 18.5)]),
            new([W("activel", 1284, 455, 60, 18.5)]), // this zoom missed the highlighted row's name
            new([W("Objective(s)", 101, 808, 110, 22.5)]),
            new([W("&", 512, 856, 15, 27), W("Find", 530, 856, 40, 27), W("the", 575, 856), W("item", 610, 856), W("in", 650, 856), W("raid:", 670, 856), W("6-STEN-14Ø-M", 720, 856, 120, 27), W("military", 850, 856), W("battery", 920, 856)]),
            new([W("&", 713, 931, 15, 26.5), W("Hand", 735, 931), W("over", 780, 931), W("the", 820, 931), W("item", 850, 931)]),
            new([W("&", 450, 1005, 15, 27.5), W("Find", 470, 1005), W("the", 515, 1005), W("item", 550, 1005), W("in", 590, 1005), W("raid:", 610, 1005), W("OFZ", 660, 1005), W("3øx165mm", 700, 1005, 90, 27.5), W("shell", 800, 1005)]),
            new([W("ø/3", 1272, 1010, 30, 19)]),
            new([W("&", 577, 1080, 15, 27), W("Hand", 600, 1080), W("over", 645, 1080), W("the", 690, 1080), W("items", 720, 1080)]),
            new([W("Rewards", 101, 1152, 80, 18.5)]),
        ]);
        var pass2 = new OcrPage(2560, 1440,
        [
            .. header,
            new([W("Provide", 363, 317, 70, 18.5), W("Viewership", 440, 317, 100, 18.5)]), new([W("activel", 1284, 317, 60, 18.5)]),
            new([W("Regulated", 363, 454, 90, 18.5), W("Materials", 460, 454, 90, 18.5)]), new([W("Any", 1052, 454, 35, 18.5), W("location", 1090, 454, 70, 18.5)]), new([W("activel", 1284, 455, 60, 18.5)]),
        ]);
        var stash = new OcrPage(2560, 1440, [new OcrLine([W("SORT", 1888, 84), W("TABLE", 1930, 83)])]);

        Assert.True(TaskScreen.IsTaskScreen([pass1]));
        Assert.False(TaskScreen.IsTaskScreen([stash]));

        var read = TaskScreen.Read([pass1, pass2], tasks, [("tour", "Tour")], "USEC");

        Assert.Equal(new[] { "regulated", "viewership" }, read.Rows.Select(r => r.TaskId).Order().ToArray());
        Assert.All(read.Rows, r => Assert.Equal("active", r.Status));
        Assert.Equal("regulated", read.Open?.TaskId);
        var count = Assert.Single(read.Objectives); // only the shells show a count; the ticks aren't text
        Assert.Equal("ofz", count.ObjectiveId);
        Assert.Equal(0, count.Done);

        // Every objective of the open quest gets an area right after its text (and count) where a tick would be.
        Assert.Equal(new[] { "bat", "bat-give", "ofz", "ofz-give" }, read.Ticks!.Select(t => t.ObjectiveId).Order().ToArray());
        var shellTick = read.Ticks!.Single(t => t.ObjectiveId == "ofz").Area;
        Assert.InRange(shellTick.X, 835, 845);       // "shell" ends at 840
        Assert.True(shellTick.Right > 1302 + 30, "reaches past the 0/3 count");
        Assert.InRange(shellTick.Y + shellTick.H / 2, 1010, 1028);
        Assert.InRange(read.TickPixels, 35, 45);

        // Each row's progress bar sits in the Progress column (header middle 1554 here), level with its status word.
        var viewership = read.Rows.Single(r => r.TaskId == "viewership");
        var bar = read.BarArea(viewership);
        Assert.NotNull(bar);
        Assert.InRange(bar.X, 1420, 1440);
        Assert.InRange(bar.Right, 1670, 1690);
        Assert.True(bar.Y < 317 && bar.Bottom > 317 + 40, "covers the bar a little below the status word");
        // The game rounds down: a bar 196 of 225 pixels full is 87%, 150 of 225 is 66%, 56 of 225 is 25%.
        Assert.Equal(87, TaskScreen.Percent(196 / 225.0));
        Assert.Equal(66, TaskScreen.Percent(150 / 225.0));
        Assert.Equal(25, TaskScreen.Percent(56 / 225.0));
        Assert.Equal(0, TaskScreen.Percent(0));
        Assert.Equal(100, TaskScreen.Percent(1));
        Assert.Null(TaskScreen.Percent(-1));

        var story = new OcrPage(2560, 1440, [.. header, new([W("Tour", 364, 317, 40, 18.5)]), new([W("activel", 1284, 317, 60, 18.5)])]);
        var chapter = Assert.Single(TaskScreen.Read([story], tasks, [("tour", "Tour")], "USEC").Rows);
        Assert.Equal("tour", chapter.ChapterId);

        // Two quests with one name: unreadable, unless one of them is known to be running.
        var twins = new[] { Quest("nb-1", "New Beginning"), Quest("nb-2", "New Beginning") };
        var nb = new OcrPage(2560, 1440, [.. header, new([W("New", 364, 317, 40, 18.5), W("Beginning", 410, 317, 90, 18.5)]), new([W("activel", 1284, 317, 60, 18.5)])]);
        Assert.Empty(TaskScreen.Read([nb], twins, [], "USEC").Rows);
        Assert.Equal("nb-2", Assert.Single(TaskScreen.Read([nb], twins, [], "USEC", new HashSet<string> { "nb-2" }).Rows).TaskId);
    }

    [Fact]
    public void Matcher_prefers_the_item_you_need_when_two_share_a_short_name()
    {
        var a = Item("water-a", "Water");
        var b = Item("water-b", "Water");
        var page = new OcrPage(1920, 1080, [new OcrLine([W("Water", 100, 100)])]);

        var match = StashMatcher.Match(page, new ShortNameIndex([a, b]), new HashSet<string> { "water-b" });

        Assert.Equal(1, match.Items["water-b"]);
        Assert.True(Assert.Single(match.Hits).Ambiguous);
    }

    private static StashHit At(string id, double x, double y) => new(id, 1, id, false, x, y);

    private static StashPage Shot(DateTimeOffset at, params StashHit[] hits) => new()
    {
        At = at,
        Hits = hits.ToList(),
        Found = hits.GroupBy(h => h.ItemId).ToDictionary(g => g.Key, g => g.Count()),
        Cell = 84, // 1440p
    };

    [Fact]
    public void Store_adds_pages_taken_together_and_later_screenshots_only_update_what_they_show()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "test-tmp", Guid.NewGuid().ToString("N"));
        var store = new StashStore(new AppPaths { DataDir = dir });
        var t0 = DateTimeOffset.Now;

        // The scan: two pages, the second scrolled down so GPU and bolts show again (counted once).
        Assert.Equal("new", store.AddPage("pvp", Shot(t0, At("s1", 100, 200), At("s2", 300, 200), At("s3", 500, 200), At("s4", 700, 200), At("gpu", 100, 500), At("bolts", 300, 500)), []).Kind);
        Assert.Equal("page", store.AddPage("pvp", Shot(t0.AddMinutes(1), At("gpu", 100, 200), At("bolts", 300, 200), At("ledx", 500, 600)), []).Kind);
        var s = store.Snapshot("pvp");
        Assert.Equal(7, s.Items.Values.Sum());

        // After a raid, the first page again: the GPU's spot is empty, the bolts' spot holds Tushonka, and M.parts are new.
        var after = store.AddPage("pvp", Shot(t0.AddHours(2), At("s1", 100, 200), At("s2", 300, 200), At("s3", 500, 200), At("s4", 700, 200), At("tushonka", 300, 500), At("mparts", 900, 900)), []);
        Assert.Equal("update", after.Kind);
        Assert.Equal(["mparts", "tushonka"], after.Added.Keys.Order());
        Assert.Equal(["bolts", "gpu"], after.Removed.Keys.Order());
        s = store.Snapshot("pvp");
        Assert.False(s.Items.ContainsKey("gpu"));
        Assert.Equal(1, s.Items["ledx"]); // not on that screenshot: left alone
        Assert.Equal(7, s.Items.Values.Sum());

        // A case opened for the first time: nothing lines up, so it all adds.
        store.AddPage("pvp", Shot(t0.AddHours(3), At("case1", 1500, 300), At("case2", 1600, 300)), []);
        Assert.Equal(9, store.Snapshot("pvp").Items.Values.Sum());

        // Too few matches to be sure: a misread isn't taken as things gone.
        var unsure = store.AddPage("pvp", Shot(t0.AddHours(4), At("s1", 100, 200), At("s2", 300, 200)), []);
        Assert.Empty(unsure.Removed);

        // A long run of later screenshots is a new full scan and replaces the old one.
        StashAdd last = null!;
        for (var i = 0; i < 6; i++) last = store.AddPage("pvp", Shot(t0.AddHours(5).AddSeconds(30 * i), At("n" + i, 100, 200)), []);
        Assert.Equal("rescan", last.Kind);
        s = store.Snapshot("pvp");
        Assert.Equal(6, s.Items.Count);
        Assert.False(s.Items.ContainsKey("ledx"));
        Assert.Empty(store.Snapshot("pve").Items);
    }

    // ---------- planner: what your quests prove, and quick wins ----------

    private const string Prapor = "prapor";

    private static TaskInfo Task(string id, int minLevel = 1, int ll = 0, TaskObjective[]? objectives = null) => new(
        id, id.ToUpperInvariant(), Prapor, "customs", minLevel, "Any", false, false, 1000, "",
        [], ll > 0 ? [new TraderRequirement(Prapor, "level", ">=", ll)] : [], false,
        objectives ?? [new TaskObjective(id + "-o", "do it", "visit", false, 1, false, [], ["customs"], [])], []);

    private static GameDataSnapshot Data(TaskInfo[] tasks, ItemInfo[]? items = null) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo> { [Prapor] = new(Prapor, "Prapor", "prapor", "", []) },
        Stations = new Dictionary<string, StationInfo>(),
        Items = (items ?? Catalog).ToDictionary(i => i.Id),
        Maps = new Dictionary<string, MapInfo>
        {
            ["customs"] = new("customs", "Customs", "customs", "bigmap", "maps/customs_preset.bundle", 180, 35, [], [], [], []),
        },
    };

    [Fact]
    public void Started_quests_prove_a_minimum_level_and_trader_level()
    {
        var data = Data([Task("mid", minLevel: 22, ll: 2), Task("high", minLevel: 30), Task("low", minLevel: 10, ll: 2), Task("ll3", ll: 3)]);
        var p = new ModeProgress();
        p.Tasks["mid"] = new TaskProgress { Status = "active", Source = "log" };

        var floors = Planner.ComputeFloors(data, p);
        Assert.Equal(22, floors.Level);
        Assert.Equal("MID", floors.LevelBecause);
        Assert.Equal(2, floors.Traders[Prapor]);

        var tasks = Planner.Tasks(data, p).ToDictionary(t => t.Id);
        Assert.Empty(tasks["low"].Notes);                                   // level 10 and LL2 are both proven
        Assert.Contains(tasks["high"].Notes, n => n.Contains("at least 22"));
        Assert.Contains(tasks["ll3"].Notes, n => n.Contains("LL3"));
    }

    [Fact]
    public void Stash_turns_into_hand_in_quick_wins_and_a_sell_list()
    {
        var give = new TaskObjective("give-o", "Hand over Salewa", "giveItem", false, 2, true, ["salewa"], [], []);
        var data = Data([Task("medic", objectives: [give])]);
        var p = new ModeProgress();
        p.Tasks["medic"] = new TaskProgress { Status = "active", Source = "log" };
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["salewa"] = 3, ["ledx"] = 1 } };

        var plan = Planner.Build(data, p, "pvp", stash);

        var win = Assert.Single(plan.Stash!.HandIn);
        Assert.True(win.Ready);
        Assert.Equal("MEDIC", win.Title);
        Assert.Contains("Found-in-raid", win.Detail);
        Assert.Equal("now", plan.Stash.Rows.Single(r => r.ItemId == "salewa").Bucket);
        Assert.Equal("sell", plan.Stash.Rows.Single(r => r.ItemId == "ledx").Bucket);
        Assert.Equal(3, plan.Items.Single(i => i.ItemId == "salewa").Have);
    }

    [Fact]
    public void Cases_holding_the_stash_are_never_offered_for_selling()
    {
        var items = Catalog.Append(Item("itemcase", "Items", types: ["container"])).ToArray();
        var data = Data([Task("medic")], items);
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["itemcase"] = 2, ["ledx"] = 1 } };

        var plan = Planner.Build(data, new ModeProgress(), "pvp", stash);

        var cases = plan.Stash!.Rows.Single(r => r.ItemId == "itemcase");
        Assert.Equal("keep", cases.Bucket);
        Assert.Equal(0, cases.Spare);
        Assert.Contains("Storage", cases.For);
        Assert.Equal("sell", plan.Stash.Rows.Single(r => r.ItemId == "ledx").Bucket);
        Assert.Equal(plan.Stash.Rows.Single(r => r.ItemId == "ledx").SellPrice, plan.Stash.SellTotal);
    }

    [Fact]
    public void Any_of_hand_in_leaves_items_another_quest_asks_for_by_name()
    {
        var anyMed = new TaskObjective("any-o", "Hand over any medical items", "giveItem", false, 3, true, ["salewa", "ledx", "tushonka"], [], []);
        var ledxOnly = new TaskObjective("ledx-o", "Hand over a LEDX", "giveItem", false, 1, true, ["ledx"], [], []);
        var data = Data([Task("medic", objectives: [anyMed]), Task("surgeon", objectives: [ledxOnly])]);
        var p = new ModeProgress();
        p.Tasks["medic"] = new TaskProgress { Status = "active", Source = "log" };
        p.Tasks["surgeon"] = new TaskProgress { Status = "active", Source = "log" };
        var stash = new StashSnapshot { ScannedAt = DateTimeOffset.Now, Items = new() { ["salewa"] = 2, ["ledx"] = 1, ["tushonka"] = 1 } };

        var plan = Planner.Build(data, p, "pvp", stash);

        var medic = plan.Stash!.HandIn.Single(w => w.Id == "medic");
        var line = Assert.Single(medic.Items);
        Assert.Equal(3, line.Have);                 // 2 Salewa + 1 Tushonka, not the LEDX
        Assert.True(medic.Ready);
        Assert.DoesNotContain("LEDX", line.Uses);
        Assert.Equal(["SURGEON"], plan.Stash.Rows.Single(r => r.ItemId == "ledx").For);
        Assert.Equal(1, plan.Stash.Rows.Single(r => r.ItemId == "ledx").NeedNow);
    }
}
