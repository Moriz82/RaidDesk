using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Logs;
using RaidDesk.Planning;

namespace RaidDesk.Tests;

public class ArenaTests
{
    // Lines as Arena 0.6.3 writes them to its lifecycle log (ip/sid shortened).
    private const string Session = """
        2026-12-18 16:52:14.819|0.6.3.0.49246|Info|lifecycle|Authorised with account id 1
        2026-12-18 16:52:23.441|0.6.3.0.49246|Info|lifecycle|ApplicationState: Idle
        2026-12-18 16:53:11.175|0.6.3.0.49246|Info|lifecycle|ApplicationState: Matching
        2026-12-18 16:53:12.706|0.6.3.0.49246|Info|lifecycle|Location from backend match data: Arena_LabsReplica
        2026-12-18 16:53:19.885|0.6.3.0.49246|Info|lifecycle|Server found. ip: 1.2.3.4 port: 17003 sid: x shortId: TVFS4Z map: Arena_LabsReplica mode: LastHero
        2026-12-18 16:54:00.733|0.6.3.0.49246|Info|lifecycle|ApplicationState: Gameplay
        2026-12-18 16:54:01.000|0.6.3.0.49246|Info|lifecycle|GameplayState: Running
        2026-12-18 16:54:35.000|0.6.3.0.49246|Info|lifecycle|GameplayState: Dead
        2026-12-18 16:54:41.000|0.6.3.0.49246|Info|lifecycle|GameplayState: Running
        2026-12-18 16:54:50.000|0.6.3.0.49246|Info|lifecycle|GameplayState: Dead
        2026-12-18 17:01:30.184|0.6.3.0.49246|Info|lifecycle|GameplayState: MatchEnd
        2026-12-18 17:01:50.733|0.6.3.0.49246|Info|lifecycle|ApplicationState: Idle
        2026-12-18 17:17:34.543|0.6.3.0.49246|Info|lifecycle|ApplicationState: Matching
        2026-12-18 17:18:02.429|0.6.3.0.49246|Info|lifecycle|Matching cancelled: UI
        2026-12-18 17:18:03.085|0.6.3.0.49246|Info|lifecycle|ApplicationState: Idle
        2026-12-18 18:01:58.221|0.6.3.0.49246|Info|lifecycle|ApplicationState: Matching
        2026-12-18 18:02:12.888|0.6.3.0.49246|Info|lifecycle|Server found. ip: 1.2.3.4 port: 17003 sid: y shortId: ABCDEF map: Arena_Prison mode: CheckPoint
        2026-12-18 18:03:49.721|0.6.3.0.49246|Info|lifecycle|ApplicationState: Gameplay
        2026-12-18 18:04:08.000|0.6.3.0.49246|Info|lifecycle|GameplayState: Dead
        2026-12-18 18:10:00.000|0.6.3.0.49246|Info|lifecycle|ApplicationState: Idle
        2026-12-18 18:34:13.125|0.6.3.0.49246|Info|lifecycle|ApplicationState: Matching
        2026-12-18 18:34:21.847|0.6.3.0.49246|Info|lifecycle|Server found. ip: 1.2.3.4 port: 17003 sid: z shortId: GHIJKL map: Arena_Bay5 mode: SniperPointRND
        2026-12-18 18:35:52.195|0.6.3.0.49246|Info|lifecycle|ApplicationState: Gameplay
        """;

    private static List<ArenaEvent> Events(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"raiddesk-arena-{Guid.NewGuid():N}.log");
        File.WriteAllText(path, text.Replace("\r\n", "\n") + "\n");
        try
        {
            var tail = new LogFileTail(path, 0);
            var entries = tail.ReadNew();
            Thread.Sleep(2100); // the last line is only handed out once the file has been quiet a moment
            entries.AddRange(tail.ReadNew());
            return entries.Select(ArenaParser.Parse).OfType<ArenaEvent>().ToList();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Lifecycle_log_becomes_matches_with_map_mode_deaths_and_how_they_ended()
    {
        var f = new ArenaFile();
        var feed = new List<string>();
        foreach (var ev in Events(Session)) ArenaTracker.Apply(f, ev, (t, _) => feed.Add(t));

        Assert.Equal(2, f.Matches.Count);
        var labs = f.Matches[0];
        Assert.Equal(("Arena_LabsReplica", "LastHero", 2, true), (labs.Map, labs.Mode, labs.Deaths, labs.Finished));
        Assert.Equal("Labs Replica", ArenaNames.Map(labs.Map));
        var prison = f.Matches[1];
        Assert.Equal(("CheckPoint", 1, false), (prison.Mode, prison.Deaths, prison.Finished)); // left before the end

        // The match being played right now.
        Assert.Equal(ArenaPhase.InMatch, f.Phase);
        Assert.Equal("Arena_Bay5", f.Current!.Map);
        Assert.Equal("Bay 5", ArenaNames.Map(f.Current.Map));
        Assert.Equal("SniperPoint", ArenaNames.Mode(f.Current.Mode));

        Assert.Contains("Arena match over: LastHero on Labs Replica, 7 min, 2 deaths", feed);
        Assert.Contains(feed, t => t.StartsWith("Left an Arena match: CheckPoint on Prison"));

        // A match with no end for an hour (game closed) is closed, not left open forever.
        Assert.True(ArenaTracker.ExpireStale(f, f.Current.StartedAt!.Value.AddMinutes(61)));
        Assert.Null(f.Current);
        Assert.Equal(3, f.Matches.Count);
    }

    [Fact]
    public void Only_lifecycle_lines_are_read()
    {
        var e = new LogEntry(DateTimeOffset.Now, "0.6.3.0.49246|Info|application|GameplayState: MatchEnd", null);
        Assert.Null(ArenaParser.Parse(e));
    }

    private static TaskInfo Quest(string id, string text, int count = 0, string[]? after = null) => new(
        Id: id, Name: id, TraderId: "ref", MapId: null, MinLevel: 1, Faction: "Any", Kappa: false, Lightkeeper: false, Xp: 0, WikiLink: "",
        TaskRequirements: (after ?? []).Select(a => new TaskRequirement(a, ["complete"])).ToArray(),
        TraderRequirements: [], HasUntrackedRequirements: false,
        Objectives: [new TaskObjective(id + "-o", text, "visit", false, count, false, [], [], [])],
        UnlocksTraders: []);

    private static GameDataSnapshot Data(params TaskInfo[] tasks) => new()
    {
        Mode = "pvp",
        FetchedAt = DateTimeOffset.Now,
        Tasks = tasks.ToDictionary(t => t.Id),
        Traders = new Dictionary<string, TraderInfo> { ["ref"] = new("ref", "Ref", "ref", "", []) },
        Stations = new Dictionary<string, StationInfo>(),
        Items = new Dictionary<string, ItemInfo>(),
        Maps = new Dictionary<string, MapInfo>(),
    };

    [Fact]
    public void Arena_objectives_are_recognised_with_their_modes_and_counts()
    {
        Assert.True(ArenaQuests.IsArenaObjective("Win a match in CheckPoint or LastHero mode in Arena"));
        Assert.True(ArenaQuests.IsArenaObjective("Play a match in CheckPoint or Last Hero mode"));
        Assert.True(ArenaQuests.IsArenaObjective("Eliminate enemies in any game mode in Arena"));
        Assert.False(ArenaQuests.IsArenaObjective("Plant the Arena advertisement poster in the living quarters at the Scav base on Customs"));
        Assert.False(ArenaQuests.IsArenaObjective("Obtain the item: Military checkpoint key"));
        Assert.False(ArenaQuests.IsArenaObjective("Visit the Emercom Checkpoint exit on Interchange"));

        Assert.Equal(["CheckPoint", "LastHero"], ArenaQuests.ModesIn("Play a match in CheckPoint or Last Hero mode"));
        Assert.Empty(ArenaQuests.ModesIn("Eliminate enemies in Arena"));
        Assert.Equal(3, ArenaQuests.NeedOf("win", "Win three out of six matches in TeamFight, BlastGang, or CheckPoint mode in Arena", 0));
        Assert.Equal(2, ArenaQuests.NeedOf("win", "Win 2 matches while claiming at least 3rd place", 0));
        Assert.Equal(75, ArenaQuests.NeedOf("kills", "Eliminate enemies in Arena", 75));
        Assert.True(ArenaQuests.Counts(["CheckPoint", "LastHero"], "LastHero"));
        Assert.False(ArenaQuests.Counts(["CheckPoint", "LastHero"], "SniperPointRND"));
        Assert.True(ArenaQuests.Counts([], "SniperPointRND"));
    }

    [Fact]
    public void Matches_count_only_once_the_quest_is_running_and_a_gateway_quest_is_suggested_first()
    {
        var data = Data(
            Quest("business", "Complete the task Fitness 2"),
            Quest("fitness1", "Play a match in CheckPoint or Last Hero mode", after: ["business"]),
            Quest("fitness2", "Eliminate enemies in Arena", 20, after: ["fitness1"]));
        var t0 = DateTimeOffset.Parse("2026-12-18T18:00:00+00:00");
        var matches = new[]
        {
            new ArenaMatch { Id = "1", Mode = "CheckPoint", StartedAt = t0.AddMinutes(-30), EndedAt = t0.AddMinutes(-15), Finished = true, Kills = 9 },
            new ArenaMatch { Id = "2", Mode = "SniperPointRND", StartedAt = t0.AddMinutes(5), EndedAt = t0.AddMinutes(15), Finished = true, Kills = 4 },
            new ArenaMatch { Id = "3", Mode = "LastHero", StartedAt = t0.AddMinutes(20), EndedAt = t0.AddMinutes(28), Finished = true, Kills = 7 },
        };

        // Nothing running: Arena doesn't count yet, so the hint says what to start.
        var none = ArenaQuests.Build(data, new ModeProgress { Level = 30 }, matches, null);
        Assert.Empty(none.Running);
        Assert.Equal("business", none.Next[0].Id);
        Assert.Contains("Start business at Ref in EFT first", none.Hint);
        Assert.Contains("fitness1: play a match in CheckPoint or Last Hero mode", none.Hint);

        // Fitness 1 running since t0: only the LastHero match after t0 counts, the earlier CheckPoint one doesn't.
        var p = new ModeProgress { Level = 30 };
        p.Tasks["business"] = new TaskProgress { Status = "active", Source = "log", At = t0 };
        p.Tasks["fitness1"] = new TaskProgress { Status = "active", Source = "log", At = t0 };
        var plan = ArenaQuests.Build(data, p, matches, new ArenaMatch { Id = "4", Mode = "SniperPointRND" });
        var goal = Assert.Single(plan.Running).Goals.Single();
        Assert.Equal(("play", 1, 1, true, false), (goal.Kind, goal.Need, goal.Have, goal.Done, goal.CountsNow));

        // Kills you marked add up across matches after the quest started, in any mode.
        p.Tasks["fitness1"] = new TaskProgress { Status = "completed", Source = "log", At = t0 };
        p.Tasks["fitness2"] = new TaskProgress { Status = "active", Source = "log", At = t0 };
        var kills = ArenaQuests.Build(data, p, matches, new ArenaMatch { Id = "4", Mode = "SniperPointRND" });
        var killGoal = Assert.Single(kills.Running).Goals.Single();
        Assert.Equal(("kills", 20, 11, true), (killGoal.Kind, killGoal.Need, killGoal.Have, killGoal.CountsNow));
        Assert.StartsWith("This SniperPoint match counts for fitness2", kills.Hint);
    }
}
