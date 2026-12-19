using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

public sealed record ObjectiveView(
    string Id, string Text, string Type, bool Optional, int Count, int Done, bool FoundInRaid, string[] MapIds, string[] Items);

public sealed record TaskView(
    string Id,
    string Name,
    string TraderId,
    string Trader,
    string Status,          // completed, active, failed, available, locked
    string? Source,         // log, manual, inferred
    int MinLevel,
    bool Kappa,
    bool Lightkeeper,
    int Xp,
    int Unlocks,
    double Score,
    string[] Why,
    string[] Blockers,
    string[] Notes,
    string[] MapIds,
    string WikiLink,
    ObjectiveView[] Objectives,
    int? Percent = null);   // the quest's bar on your Tasks tab when you last screenshotted it (running quests only)

public sealed record MapGroup(string Key, string MapName, string[] MapIds, double Score, TaskView[] Active, TaskView[] Available);

public sealed record NeededItem(
    string Key, string ItemId, string Name, string IconLink, int Count, bool FoundInRaid, long UnitPrice, string[] For, string[] Alternatives,
    int Have = 0, string Bg = "default", string[]? AnyOf = null);

/// <summary>An item line in a quick win: how many you have (from the stash scan) against how many it takes.</summary>
public sealed record WinItem(string ItemId, string Name, string IconLink, string Bg, int Have, int Need, bool FoundInRaid, string? Uses = null);

/// <summary>Something you can do right now with what's in your stash.</summary>
public sealed record QuickWin(string Kind, string Id, string Title, string Detail, bool Ready, WinItem[] Items);

/// <summary>One kind of item in your stash and what it's for.</summary>
public sealed record StashRow(
    string ItemId, string Name, string ShortName, string IconLink, string Bg, int Count, int NeedNow, int NeedLater,
    string[] For, string Bucket, long UnitValue, string SellTo, long SellPrice, int Keep = 0, int Spare = 0);

/// <summary>Something outside quests and Hideout that needs an item, e.g. the ending you're going for.</summary>
public sealed record ExtraNeed(string ItemId, int Count, string For, bool FoundInRaid = false);

public sealed record StashPlan(DateTimeOffset? ScannedAt, int Pages, QuickWin[] HandIn, QuickWin[] Build, StashRow[] Rows, long SellTotal);

/// <summary>What the quests you've started or finished prove about you, since the logs don't say your level.</summary>
public sealed record Floors(int Level, string? LevelBecause, Dictionary<string, int> Traders);

public sealed record HideoutReq(string Text, bool? Met);

public sealed record HideoutLevelView(int Level, long Seconds, WinItem[] Items, HideoutReq[] Requirements, long CostRub);

public sealed record StationView(
    string Id, string Name, string ImageLink, int Level, int MaxLevel, bool Ready, HideoutLevelView? Next, HideoutLevelView[] Later, int Unlocks);

public sealed record HideoutStep(
    string StationId, string Station, int ToLevel, bool Ready, string[] Missing, string[] Notes, long CostRub, int Unlocks, NeededItem[] Items);

public sealed record MoneyItem(
    string ItemId, string Name, string IconLink, long FleaPrice, long PerSlot, int Slots, string BestTrader, long TraderPrice, string SellTo, int MinFleaLevel);

public sealed record Plan(
    string Mode,
    int? Level,
    string? Faction,
    string[] Warnings,
    MapGroup[] Raids,
    TaskView[] Active,
    TaskView[] Available,
    HideoutStep[] Hideout,
    NeededItem[] Items,
    MoneyItem[] Money,
    PlanStats Stats,
    Floors Floors,
    StashPlan? Stash);

public sealed record PlanStats(int Completed, int Inferred, int Active, int Available, int Locked, int Total, int KappaDone, int KappaTotal);

/// <summary>
/// Works out what you can do next from game data plus your progress.
/// Everything here is computed; anything it can't check is labelled instead of guessed.
/// </summary>
public static partial class Planner
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^(.*?)\s*[-–]\s*Part\s+(\d+)$")]
    private static partial System.Text.RegularExpressions.Regex PartRx();

    private const string Roubles = "5449016a4bdc2d6f028b456f";
    private const string Dollars = "5696686a4bdc2da3298b456a";
    private const string Euros = "569668774bdc2da2298b4568";
    private static readonly HashSet<string> SkipMoneyTypes = ["preset", "gun", "ammo", "ammoBox"];

    private static bool IsMoney(string itemId) => itemId is Roubles or Dollars or Euros;

    private static string Money(string itemId, int count) => itemId switch
    {
        Dollars => $"${count:N0}",
        Euros => $"€{count:N0}",
        _ => $"{count:N0} ₽",
    };

    public static Dictionary<string, (string Status, string Source)> EffectiveStatus(GameDataSnapshot data, ModeProgress p)
    {
        var status = new Dictionary<string, (string Status, string Source)>();
        foreach (var (id, tp) in p.Tasks)
        {
            if (data.Tasks.ContainsKey(id)) status[id] = (tp.Status, tp.Source);
        }

        // A task you have started or finished means its "must be completed" prerequisites are done.
        var stack = new Stack<string>(status.Keys);
        while (stack.Count > 0)
        {
            if (!data.Tasks.TryGetValue(stack.Pop(), out var task)) continue;
            foreach (var req in task.TaskRequirements)
            {
                if (status.ContainsKey(req.TaskId) || !data.Tasks.ContainsKey(req.TaskId) || req.Statuses.Length != 1) continue;
                var inferred = req.Statuses[0] switch
                {
                    "complete" => "completed",
                    "failed" => "failed",
                    _ => null,
                };
                if (inferred == null) continue;
                status[req.TaskId] = (inferred, "inferred");
                stack.Push(req.TaskId);
            }
        }
        return status;
    }

    /// <summary>
    /// Lower bounds from quests you have started or finished: you can't take a level-20 quest below level 20,
    /// or a quest that needs Prapor LL2 without LL2.
    /// </summary>
    public static Floors ComputeFloors(GameDataSnapshot data, Dictionary<string, (string Status, string Source)> status)
    {
        var level = 1;
        string? because = null;
        var traders = new Dictionary<string, int>();
        foreach (var (id, s) in status)
        {
            if (s.Status is not ("active" or "completed") || !data.Tasks.TryGetValue(id, out var task)) continue;
            if (task.MinLevel > level)
            {
                level = task.MinLevel;
                because = task.Name;
            }
            foreach (var tr in task.TraderRequirements.Where(r => r.Type == "level" && r.Compare is ">=" or "=" or "=="))
            {
                var ll = (int)tr.Value;
                if (ll > traders.GetValueOrDefault(tr.TraderId)) traders[tr.TraderId] = ll;
            }
        }
        return new Floors(level, because, traders);
    }

    public static Floors ComputeFloors(GameDataSnapshot data, ModeProgress p) => ComputeFloors(data, EffectiveStatus(data, p));

    /// <summary>
    /// Your level as best known: what you entered. Quest levels only stand in when you haven't entered one,
    /// because tarkov.dev's are sometimes wrong (every Gunsmith Master part says 40, yet it runs at 32).
    /// </summary>
    private static int? KnownLevel(ModeProgress p, Floors f) => p.Level;

    private static int? KnownTraderLevel(ModeProgress p, Floors f, string traderId)
    {
        var floor = f.Traders.GetValueOrDefault(traderId);
        if (p.TraderLevels.TryGetValue(traderId, out var set)) return Math.Max(set, floor);
        return floor > 0 ? floor : null;
    }

    public static List<TaskView> Tasks(GameDataSnapshot data, ModeProgress p)
    {
        var status = EffectiveStatus(data, p);
        var floors = ComputeFloors(data, status);
        var counters = ProvenCounters(data, status);
        var views = new List<TaskView>();
        foreach (var task in data.Tasks.Values)
        {
            if (p.Faction != null && task.Faction is "USEC" or "BEAR" && task.Faction != p.Faction) continue;
            views.Add(View(data, p, task, status, floors, counters));
        }
        return views;
    }

    /// <summary>
    /// Since 1.1 most side quests unlock in batches: the game keeps a hidden counter per trader line that grows
    /// as you finish that trader's quests, and tarkov.dev lists "counter ≥ 3" instead of a prerequisite quest.
    /// The counter can't be read, but a quest you have that needed "≥ 5" proves it's at least 5.
    /// </summary>
    public static Dictionary<string, double> ProvenCounters(GameDataSnapshot data, Dictionary<string, (string Status, string Source)> status)
    {
        var proven = new Dictionary<string, double>();
        foreach (var (id, s) in status)
        {
            if (s.Status is not ("active" or "completed") || !data.Tasks.TryGetValue(id, out var task)) continue;
            foreach (var o in task.Other ?? [])
            {
                if (o.Type != "globalVariable" || o.VariableId == null) continue;
                if (o.Value > proven.GetValueOrDefault(o.VariableId)) proven[o.VariableId] = o.Value;
            }
        }
        return proven;
    }

    /// <summary>
    /// Quests a full set of Tasks screenshots shows you've finished. The game's Tasks tab lists only running
    /// quests, and you take quests as they unlock (it listed over a hundred), so a quest that is provably
    /// unlocked for you but isn't on the tab is done. Provably unlocked means level, trader level, prerequisite
    /// quests and hidden counters are all shown to be met. Left alone: choice quests (one side fails the
    /// other), quests of traders you have nothing running with, and the other variant of a quest you have.
    /// Earlier sweep results don't count as evidence.
    /// </summary>
    public static List<string> SweepFinished(GameDataSnapshot data, ModeProgress progress)
    {
        if (progress.Level is not { } level) return [];
        var p = new ModeProgress
        {
            Level = progress.Level,
            Faction = progress.Faction,
            Tasks = progress.Tasks.Where(t => t.Value.Source != "sweep").ToDictionary(t => t.Key, t => t.Value),
            TraderLevels = progress.TraderLevels,
        };
        var status = EffectiveStatus(data, p);
        var floors = ComputeFloors(data, status);
        var counters = ProvenCounters(data, status);

        var choice = new HashSet<string>();
        foreach (var t in data.Tasks.Values)
        {
            foreach (var f in t.FailsWhen)
            {
                choice.Add(t.Id);
                choice.Add(f.TaskId);
            }
        }
        var traders = status
            .Where(s => s.Value.Status is "active" or "completed" && s.Value.Source != "inferred" && data.Tasks.ContainsKey(s.Key))
            .Select(s => data.Tasks[s.Key].TraderId)
            .ToHashSet();
        static string Base(string name) => name.Replace("[PVP ZONE]", "").Trim();
        var namesKnown = status.Keys.Where(data.Tasks.ContainsKey).Select(id => Base(data.Tasks[id].Name)).ToHashSet();

        // Stricter than the game: a quest that unlocks while another is merely running ("Part 2" once
        // "Part 1" is taken) isn't counted as unlocked, because it can't be finished before the other is.
        bool Met(TaskRequirement r)
        {
            var have = status.TryGetValue(r.TaskId, out var s) ? s.Status : "none";
            return r.Statuses.Any(x => x switch
            {
                "complete" or "active" => have == "completed",
                "failed" => have == "failed",
                _ => false,
            });
        }

        // "Name - Part 3" can't be finished unless parts 1 and 2 are.
        var parts = data.Tasks.Values
            .Select(t => (t.Id, M: PartRx().Match(Base(t.Name))))
            .Where(x => x.M.Success)
            .Select(x => (x.Id, Line: x.M.Groups[1].Value, Part: int.Parse(x.M.Groups[2].Value)))
            .ToList();
        bool EarlierPartsDone(TaskInfo t)
        {
            var me = parts.FirstOrDefault(x => x.Id == t.Id);
            if (me.Id == null) return true;
            return parts.Where(x => x.Line == me.Line && x.Part < me.Part)
                .All(x => status.TryGetValue(x.Id, out var s) && s.Status == "completed");
        }

        var found = new List<string>();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var t in data.Tasks.Values)
            {
                if (status.ContainsKey(t.Id) || choice.Contains(t.Id) || progress.SweepSkip.Contains(t.Id)) continue;
                // PvP-zone event quests depend on taking part in the event; mark those by hand.
                if (t.Name.Contains("[PVP ZONE]")) continue;
                if (t.Faction is "USEC" or "BEAR" && t.Faction != p.Faction) continue;
                if (!traders.Contains(t.TraderId) || namesKnown.Contains(Base(t.Name))) continue;
                if (t.MinLevel > level || !t.TaskRequirements.All(Met) || !EarlierPartsDone(t)) continue;
                if (!t.TraderRequirements.All(r => r.Type == "level" && Compare(KnownTraderLevel(p, floors, r.TraderId) ?? 1, r.Compare, r.Value))) continue;
                if (!(t.Other ?? []).All(o => o.Type == "dialogue" || (o.Type == "globalVariable" && CounterMet(o, counters)))) continue;
                status[t.Id] = ("completed", "sweep");
                namesKnown.Add(Base(t.Name));
                found.Add(t.Id);
                changed = true;
            }
        }
        return found;
    }

    private static bool CounterMet(OtherRequirement o, Dictionary<string, double> proven)
    {
        var have = proven.GetValueOrDefault(o.VariableId ?? "");
        return o.Compare switch
        {
            ">=" or null => have >= o.Value,
            ">" => have > o.Value,
            _ => false, // "=" or "<=": can't be proven from a lower bound
        };
    }

    private static TaskView View(GameDataSnapshot data, ModeProgress p, TaskInfo task,
        Dictionary<string, (string Status, string Source)> status, Floors floors, Dictionary<string, double> counters)
    {
        string Eff(string id) => status.TryGetValue(id, out var s) ? s.Status : "none";

        var blockers = new List<string>();
        var notes = new List<string>();
        string current;
        string? source = null;

        if (status.TryGetValue(task.Id, out var known))
        {
            current = known.Status;
            source = known.Source;
        }
        else
        {
            foreach (var req in task.TaskRequirements)
            {
                var have = Eff(req.TaskId);
                var met = req.Statuses.Any(s => s switch
                {
                    "complete" => have == "completed",
                    "active" => have is "active" or "completed",
                    "failed" => have == "failed",
                    _ => false,
                });
                if (!met)
                {
                    var name = data.Tasks.TryGetValue(req.TaskId, out var r) ? r.Name : req.TaskId;
                    var need = req.Statuses.Contains("failed") ? "failed" : req.Statuses.Contains("complete") ? "done" : "started";
                    blockers.Add($"{name} ({need})");
                }
            }

            if (KnownLevel(p, floors) is { } level)
            {
                if (task.MinLevel > level) blockers.Add($"Level {task.MinLevel}");
            }
            else if (task.MinLevel > floors.Level)
            {
                notes.Add(floors.Level > 1
                    ? $"Needs level {task.MinLevel}; you're at least {floors.Level}"
                    : $"Needs level {task.MinLevel}");
            }

            if (task.Faction is "USEC" or "BEAR" && p.Faction == null) notes.Add($"{task.Faction} only");

            foreach (var tr in task.TraderRequirements)
            {
                var traderName = data.TraderName(tr.TraderId);
                if (tr.Type == "level")
                {
                    var knownLl = KnownTraderLevel(p, floors, tr.TraderId);
                    if (p.TraderLevels.ContainsKey(tr.TraderId))
                    {
                        if (!Compare(knownLl!.Value, tr.Compare, tr.Value)) blockers.Add($"{traderName} LL{tr.Value}");
                    }
                    else if (tr.Value > 1 && !(knownLl is { } k && Compare(k, tr.Compare, tr.Value)))
                    {
                        notes.Add($"Needs {traderName} LL{tr.Value}");
                    }
                }
                else
                {
                    notes.Add($"Needs {traderName} {tr.Type} {tr.Compare} {tr.Value} (not tracked)");
                }
            }

            foreach (var o in task.Other ?? [])
            {
                var traderName = data.TraderName(task.TraderId);
                if (o.Type == "globalVariable")
                {
                    if (!CounterMet(o, counters)) blockers.Add($"More {traderName} quests done first (or you already finished it)");
                }
                else if (o.Type == "dialogue")
                {
                    notes.Add($"Unlocks by talking to {data.TraderName(o.TraderIds.FirstOrDefault() ?? task.TraderId)}");
                }
                else
                {
                    notes.Add("Has an extra unlock condition RaidDesk can't check");
                }
            }

            var arena = task.Objectives.Where(o => ArenaQuests.IsArenaObjective(o.Description)).ToArray();
            if (arena.Length > 0)
            {
                var modes = arena.SelectMany(o => ArenaQuests.ModesIn(o.Description)).Distinct().ToArray();
                var any = arena.Any(o => ArenaQuests.ModesIn(o.Description).Length == 0);
                notes.Add(any || modes.Length == 0 ? "Done in Arena, any mode" : $"Done in Arena: {string.Join(", ", modes)}");
            }
            current = blockers.Count == 0 ? "available" : "locked";
        }

        var unlocks = data.UnlockCount(task.Id);
        var why = new List<string>();
        var score = 10.0;
        if (unlocks > 0)
        {
            score += 2.5 * Math.Min(unlocks, 40);
            why.Add($"opens {unlocks} later quest{(unlocks == 1 ? "" : "s")}");
        }
        if (task.UnlocksTraders.Length > 0)
        {
            score += 40;
            why.Add("unlocks " + string.Join(", ", task.UnlocksTraders.Select(data.TraderName)));
        }
        if (task.Kappa)
        {
            score += 10;
            why.Add("Kappa");
        }
        if (task.Lightkeeper)
        {
            score += 5;
            why.Add("Lightkeeper");
        }
        score += task.Xp / 2000.0;

        var objectives = task.Objectives.Where(o => !task.IsHidden(o.Id)).Select(o => new ObjectiveView(
            o.Id,
            o.Description,
            o.Type,
            o.Optional,
            o.Count,
            Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id)),
            o.FoundInRaid,
            ObjectiveMaps(o),
            o.ItemIds.Take(6).Select(data.ItemName).Concat(o.ItemIds.Length > 6 ? [$"+{o.ItemIds.Length - 6} more"] : []).ToArray()))
            .ToArray();

        // An "anywhere" objective (6+ maps) can be done on the maps the other objectives send you to, so it doesn't add the rest.
        var pending = objectives.Where(o => o.Done < o.Count && o.MapIds.Length > 0).ToArray();
        var placed = pending.Where(o => o.MapIds.Length < 6).ToArray();
        var pendingMaps = (placed.Length > 0 ? placed : pending).SelectMany(o => o.MapIds).ToHashSet();
        if (task.MapId != null && pendingMaps.Count == 0) pendingMaps.Add(task.MapId);

        return new TaskView(
            task.Id, task.Name, task.TraderId, data.TraderName(task.TraderId), current, source,
            task.MinLevel, task.Kappa, task.Lightkeeper, task.Xp, unlocks, Math.Round(score, 1),
            why.ToArray(), blockers.ToArray(), notes.ToArray(), pendingMaps.ToArray(), task.WikiLink, objectives,
            current == "active" && p.Percent.TryGetValue(task.Id, out var pct) ? pct : null);
    }

    private static string[] ObjectiveMaps(TaskObjective o) =>
        o.MapIds.Concat(o.Zones.Select(z => z.MapId)).Where(m => m.Length > 0).Distinct().ToArray();

    private static bool Compare(double have, string op, double want) => op switch
    {
        ">" => have > want,
        "<" => have < want,
        "<=" => have <= want,
        "=" or "==" => Math.Abs(have - want) < 0.001,
        _ => have >= want,
    };

    public static Plan Build(GameDataSnapshot data, ModeProgress p, string mode, Stash.StashSnapshot? stash = null, IReadOnlyList<ExtraNeed>? extra = null)
    {
        var tasks = Tasks(data, p);
        var floors = ComputeFloors(data, p);
        var active = tasks.Where(t => t.Status == "active").OrderByDescending(t => t.Score).ToArray();
        var available = tasks.Where(t => t.Status == "available").OrderByDescending(t => t.Score).ThenBy(t => t.MinLevel).ToArray();

        var warnings = new List<string>();
        if (p.Level == null)
        {
            warnings.Add(floors.Level > 1
                ? $"The game doesn't log your level. Your quests show you're at least level {floors.Level}; set your exact level for exact filtering."
                : "The game doesn't log your level. Set it so quests are filtered correctly.");
        }
        if (p.Faction == null) warnings.Add("Set USEC or BEAR so the other faction's quests are hidden.");
        if (p.Hideout.Count == 0) warnings.Add("Set your Hideout levels so upgrade advice matches your hideout.");
        if (p.Tasks.Count == 0) warnings.Add("No quest progress yet. Accept or hand in a quest in game and it shows up here.");

        var hideout = HideoutSteps(data, p, floors);
        var items = NeededItems(data, p, active, available.Take(30).ToArray(), hideout, extra ?? []);
        StashPlan? stashPlan = null;
        if (stash is { ScannedAt: not null })
        {
            items = items.Select(i => i with { Have = HaveFor(i, stash.Items, data) }).ToArray();
            stashPlan = StashPlanFor(data, p, tasks, hideout, stash, extra ?? []);
        }

        return new Plan(
            mode,
            p.Level,
            p.Faction,
            warnings.ToArray(),
            RaidGroups(data, active, available.Take(30).ToArray()),
            active,
            available,
            hideout,
            items,
            Money(data, p),
            new PlanStats(
                Completed: tasks.Count(t => t.Status == "completed"),
                Inferred: tasks.Count(t => t.Source == "inferred"),
                Active: active.Length,
                Available: available.Length,
                Locked: tasks.Count(t => t.Status == "locked"),
                Total: tasks.Count,
                KappaDone: tasks.Count(t => t.Kappa && t.Status == "completed"),
                KappaTotal: tasks.Count(t => t.Kappa)),
            floors,
            stashPlan);
    }

    /// <summary>Groups pending objectives by map so one raid can cover several quests.</summary>
    private static MapGroup[] RaidGroups(GameDataSnapshot data, TaskView[] active, TaskView[] available)
    {
        var groups = new Dictionary<string, (HashSet<string> MapIds, List<TaskView> Active, List<TaskView> Available)>();
        void Add(TaskView t, bool isActive)
        {
            var names = t.MapIds.Length == 0
                ? new[] { ("Any location", (string?)null) }
                : t.MapIds.Select(id => (data.MapName(id), (string?)id)).DistinctBy(x => x.Item1).ToArray();
            foreach (var (name, id) in names)
            {
                if (!groups.TryGetValue(name, out var g)) groups[name] = g = (new HashSet<string>(), [], []);
                if (id != null) g.MapIds.Add(id);
                (isActive ? g.Active : g.Available).Add(t);
            }
        }
        foreach (var t in active) Add(t, true);
        foreach (var t in available) Add(t, false);

        return groups
            .Select(g => new MapGroup(
                g.Key,
                g.Key,
                g.Value.MapIds.ToArray(),
                Math.Round(g.Value.Active.Sum(t => t.Score * 1.5) + g.Value.Available.Sum(t => t.Score), 1),
                g.Value.Active.ToArray(),
                g.Value.Available.ToArray()))
            .OrderBy(g => g.Key == "Any location" ? 1 : 0)
            .ThenByDescending(g => g.Score)
            .ToArray();
    }

    private static NeededItem[] NeededItems(GameDataSnapshot data, ModeProgress p, TaskView[] active, TaskView[] available, HideoutStep[] hideout, IReadOnlyList<ExtraNeed> extra)
    {
        var rows = new Dictionary<string, NeededItem>();
        void AddRow(string key, string itemId, int count, bool fir, string forWhat, string[] alternatives, string[]? anyOf = null)
        {
            if (itemId == Roubles || itemId == Dollars || itemId == Euros) return; // money isn't an item to keep
            var item = data.Items.GetValueOrDefault(itemId);
            if (rows.TryGetValue(key, out var row))
            {
                rows[key] = row with { Count = row.Count + count, For = row.For.Append(forWhat).Distinct().ToArray() };
            }
            else
            {
                rows[key] = new NeededItem(key, itemId, item?.Name ?? itemId, item?.IconLink ?? "", count, fir,
                    item != null ? UnitPrice(data, item) : 0, [forWhat], alternatives, Bg: item?.BackgroundColor ?? "default", AnyOf: anyOf);
            }
        }

        foreach (var t in active.Concat(available))
        {
            if (!data.Tasks.TryGetValue(t.Id, out var task)) continue;
            foreach (var o in task.Objectives.Where(o => o.Type == "giveItem" && o.ItemIds.Length > 0))
            {
                var remaining = o.Count - Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id));
                if (remaining <= 0) continue;
                var label = t.Status == "active" ? t.Name : $"{t.Name} (next)";
                if (o.ItemIds.Length == 1)
                {
                    AddRow($"{o.ItemIds[0]}|{o.FoundInRaid}", o.ItemIds[0], remaining, o.FoundInRaid, label, []);
                }
                else
                {
                    // "Hand over any N of these": one row for the whole objective.
                    AddRow($"any|{o.Id}", o.ItemIds[0], remaining, o.FoundInRaid, label,
                        o.ItemIds.Take(8).Select(data.ItemName).ToArray(), o.ItemIds);
                }
            }
        }

        foreach (var step in hideout)
        {
            foreach (var item in step.Items)
            {
                AddRow($"{item.ItemId}|{item.FoundInRaid}", item.ItemId, item.Count, item.FoundInRaid, $"{step.Station} L{step.ToLevel}", []);
            }
        }

        foreach (var x in extra) AddRow($"{x.ItemId}|{x.FoundInRaid}", x.ItemId, x.Count, x.FoundInRaid, x.For, []);

        return rows.Values
            .OrderByDescending(r => r.FoundInRaid)
            .ThenByDescending(r => r.UnitPrice * r.Count)
            .ToArray();
    }

    private static HideoutStep[] HideoutSteps(GameDataSnapshot data, ModeProgress p, Floors floors)
    {
        var steps = new List<HideoutStep>();
        foreach (var station in data.Stations.Values)
        {
            var current = p.Hideout.GetValueOrDefault(station.Id);
            var next = station.Levels.FirstOrDefault(l => l.Level == current + 1);
            if (next == null) continue;

            var missing = new List<string>();
            var notes = new List<string>();
            foreach (var req in next.Stations)
            {
                if (p.Hideout.GetValueOrDefault(req.StationId) < req.Level)
                {
                    var name = data.Stations.TryGetValue(req.StationId, out var s) ? s.Name : req.StationId;
                    missing.Add($"{name} L{req.Level}");
                }
            }
            foreach (var tr in next.Traders)
            {
                var name = data.TraderName(tr.TraderId);
                var known = KnownTraderLevel(p, floors, tr.TraderId);
                if (p.TraderLevels.ContainsKey(tr.TraderId))
                {
                    if (!Compare(known!.Value, tr.Compare, tr.Value)) missing.Add($"{name} LL{tr.Value}");
                }
                else if (!(known is { } k && Compare(k, tr.Compare, tr.Value)))
                {
                    notes.Add($"Needs {name} LL{tr.Value}");
                }
            }
            foreach (var skill in next.Skills) notes.Add($"Needs skill {skill} (not tracked)");

            var items = next.Items.Select(r =>
            {
                var item = data.Items.GetValueOrDefault(r.ItemId);
                return new NeededItem($"{r.ItemId}|{r.FoundInRaid}", r.ItemId, item?.Name ?? r.ItemId, item?.IconLink ?? "",
                    r.Count, r.FoundInRaid, item != null ? UnitPrice(data, item) : 0, [$"{station.Name} L{next.Level}"], [],
                    Bg: item?.BackgroundColor ?? "default");
            }).ToArray();

            var unlocks = data.Stations.Values.SelectMany(s => s.Levels)
                .Count(l => l.Stations.Any(r => r.StationId == station.Id && r.Level == next.Level));

            steps.Add(new HideoutStep(
                station.Id,
                station.Name,
                next.Level,
                missing.Count == 0,
                missing.ToArray(),
                notes.ToArray(),
                items.Sum(i => i.UnitPrice * i.Count),
                unlocks,
                items));
        }

        return steps
            .OrderByDescending(s => s.Ready)
            .ThenByDescending(s => s.Unlocks)
            .ThenBy(s => s.CostRub)
            .ToArray();
    }

    // ---------- Hideout page ----------

    /// <summary>
    /// Every station with its next level and the levels after it. Requirements are marked met, not met,
    /// or unknown (Met = null) when RaidDesk can't check them, such as skills.
    /// </summary>
    public static StationView[] Hideout(GameDataSnapshot data, ModeProgress p, Stash.StashSnapshot? stash)
    {
        var floors = ComputeFloors(data, p);
        var have = stash is { ScannedAt: not null } ? stash.Items : new Dictionary<string, int>();
        var views = new List<StationView>();
        foreach (var station in data.Stations.Values)
        {
            var built = p.Hideout.GetValueOrDefault(station.Id);
            HideoutLevelView LevelView(HideoutLevel level)
            {
                var reqs = new List<HideoutReq>();
                foreach (var r in level.Stations)
                {
                    var name = data.Stations.TryGetValue(r.StationId, out var s) ? s.Name : r.StationId;
                    reqs.Add(new HideoutReq($"{name} level {r.Level}", p.Hideout.GetValueOrDefault(r.StationId) >= r.Level));
                }
                foreach (var tr in level.Traders)
                {
                    var known = KnownTraderLevel(p, floors, tr.TraderId);
                    bool? met = known is { } k && Compare(k, tr.Compare, tr.Value) ? true
                        : p.TraderLevels.ContainsKey(tr.TraderId) ? false : null;
                    reqs.Add(new HideoutReq($"{data.TraderName(tr.TraderId)} LL{tr.Value}", met));
                }
                foreach (var skill in level.Skills) reqs.Add(new HideoutReq($"Skill {skill}", null));
                var items = level.Items.Select(r => Win(data, r.ItemId, null, have.GetValueOrDefault(r.ItemId), r.Count, r.FoundInRaid)).ToArray();
                var cost = level.Items.Sum(r => data.Items.TryGetValue(r.ItemId, out var it) ? UnitPrice(data, it) * r.Count : 0);
                return new HideoutLevelView(level.Level, level.ConstructionSeconds, items, reqs.ToArray(), cost);
            }

            var next = station.Levels.FirstOrDefault(l => l.Level == built + 1);
            var nextView = next != null ? LevelView(next) : null;
            var unlocks = next == null ? 0 : data.Stations.Values.SelectMany(s => s.Levels)
                .Count(l => l.Stations.Any(r => r.StationId == station.Id && r.Level == next.Level));
            views.Add(new StationView(
                station.Id, station.Name, station.ImageLink, built, station.Levels.Length,
                nextView != null && nextView.Requirements.All(r => r.Met != false),
                nextView,
                station.Levels.Where(l => l.Level > built + 1).Select(LevelView).ToArray(),
                unlocks));
        }
        return views
            .OrderByDescending(v => v.Next != null)
            .ThenByDescending(v => v.Ready)
            .ThenByDescending(v => v.Unlocks)
            .ThenBy(v => v.Name)
            .ToArray();
    }

    // ---------- stash ----------

    /// <summary>Items any active or startable quest, or the next Hideout levels, will ask for. Used to settle look-alike names.</summary>
    public static HashSet<string> NeededItemIds(GameDataSnapshot data, ModeProgress p)
    {
        var ids = new HashSet<string>();
        foreach (var t in Tasks(data, p).Where(t => t.Status is "active" or "available"))
        {
            if (!data.Tasks.TryGetValue(t.Id, out var task)) continue;
            foreach (var o in task.Objectives.Where(o => o.Type == "giveItem")) ids.UnionWith(o.ItemIds);
        }
        foreach (var step in HideoutSteps(data, p, ComputeFloors(data, p)))
        {
            ids.UnionWith(step.Items.Select(i => i.ItemId));
        }
        return ids;
    }

    private static int HaveFor(NeededItem row, Dictionary<string, int> stash, GameDataSnapshot data) =>
        row.AnyOf is { Length: > 0 } any ? any.Sum(id => stash.GetValueOrDefault(id)) : stash.GetValueOrDefault(row.ItemId);

    private static WinItem Win(GameDataSnapshot data, string itemId, string? label, int have, int need, bool fir)
    {
        var item = data.Items.GetValueOrDefault(itemId);
        return new WinItem(itemId, label ?? item?.Name ?? itemId, item?.IconLink ?? "", item?.BackgroundColor ?? "default", have, need, fir);
    }

    /// <summary>
    /// Picks stash items for an "any of these" hand-in: cheapest first, and never an item that a
    /// specific quest or Hideout level asks for by name (so a LEDX isn't spent on "any medical item").
    /// Only copies beyond what those named requests need are used.
    /// </summary>
    internal static List<(string Id, int Count)> PickAnyOf(GameDataSnapshot data, IEnumerable<string> ids, IReadOnlyDictionary<string, int> have, int need, IReadOnlyDictionary<string, int> reserved)
    {
        int Spare(string id) => have.GetValueOrDefault(id) - reserved.GetValueOrDefault(id);
        var picks = new List<(string, int)>();
        foreach (var id in ids.Where(id => Spare(id) > 0)
                     .OrderBy(id => data.Items.TryGetValue(id, out var it) ? UnitPrice(data, it) : long.MaxValue))
        {
            if (need <= 0) break;
            var n = Math.Min(need, Spare(id));
            picks.Add((id, n));
            need -= n;
        }
        return picks;
    }

    private static StashPlan StashPlanFor(GameDataSnapshot data, ModeProgress p, List<TaskView> tasks, HideoutStep[] hideout, Stash.StashSnapshot stash, IReadOnlyList<ExtraNeed> extra)
    {
        var have = stash.Items;
        var open = tasks.Where(t => t.Status is "active" or "available" or "locked").ToList();

        // Items something asks for by name, plus everything you locked. "Any of" hand-ins leave these alone.
        var reserved = new Dictionary<string, int>();
        void Reserve(string id, int n) => reserved[id] = reserved.GetValueOrDefault(id) + n;
        foreach (var (id, n) in p.Keep) Reserve(id, n);
        foreach (var x in extra) Reserve(x.ItemId, x.Count);
        foreach (var t in open)
        {
            if (!data.Tasks.TryGetValue(t.Id, out var task)) continue;
            foreach (var o in task.Objectives.Where(o => o.Type == "giveItem" && o.ItemIds.Length == 1))
                Reserve(o.ItemIds[0], o.Count - Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id)));
        }
        foreach (var station in data.Stations.Values)
        {
            var built = p.Hideout.GetValueOrDefault(station.Id);
            foreach (var level in station.Levels.Where(l => l.Level > built))
                foreach (var r in level.Items) Reserve(r.ItemId, r.Count);
        }

        // Quests whose hand-ins your stash already covers (or partly covers).
        var handIn = new List<QuickWin>();
        foreach (var t in tasks.Where(t => t.Status is "active" or "available"))
        {
            if (!data.Tasks.TryGetValue(t.Id, out var task)) continue;
            var lines = new List<WinItem>();
            foreach (var o in task.Objectives.Where(o => o.Type == "giveItem" && o.ItemIds.Length > 0 && !o.Optional && !o.ItemIds.All(IsMoney)))
            {
                var need = o.Count - Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id));
                if (need <= 0) continue;
                if (o.ItemIds.Length == 1)
                {
                    lines.Add(Win(data, o.ItemIds[0], null, have.GetValueOrDefault(o.ItemIds[0]), need, o.FoundInRaid));
                    continue;
                }
                var picks = PickAnyOf(data, o.ItemIds, have, need, reserved);
                var icon = picks.Count > 0 ? picks[0].Id : o.ItemIds[0];
                var uses = picks.Count > 0 ? string.Join(", ", picks.Select(x => $"{x.Count}× {data.ItemName(x.Id)}")) : null;
                lines.Add(Win(data, icon, $"Any of {o.ItemIds.Length} items", picks.Sum(x => x.Count), need, o.FoundInRaid) with { Uses = uses });
            }
            if (lines.Count == 0 || lines.All(l => l.Have == 0)) continue;

            var ready = lines.All(l => l.Have >= l.Need);
            var onlyItems = task.Objectives.All(o => o.Optional || o.Type is "giveItem" or "findItem");
            var detail = (t.Status, ready, onlyItems) switch
            {
                ("available", true, true) => "Start it and hand these in straight away.",
                ("available", true, false) => "Start it; the items are already covered.",
                ("available", false, _) => "Worth starting; you have some of the items.",
                (_, true, true) => "Hand these in now.",
                (_, true, false) => "Items ready; finish the other objectives.",
                _ => "Partly covered.",
            };
            var used = lines.Where(l => l.Uses != null).Select(l => l.Uses).ToArray();
            if (used.Length > 0) detail += $" Counts {string.Join("; ", used)}.";
            if (lines.Any(l => l.FoundInRaid)) detail += " Found-in-raid copies only.";
            handIn.Add(new QuickWin("handin", t.Id, t.Name, detail, ready, lines.ToArray()));
        }

        // Hideout upgrades you could build with what's in the stash.
        var build = new List<QuickWin>();
        foreach (var step in hideout.Where(s => s.Ready && s.Items.Length > 0))
        {
            // Money isn't read from screenshots (stack counts are too small to trust), so it's listed as a cost, not checked.
            var lines = step.Items.Where(i => !IsMoney(i.ItemId))
                .Select(i => Win(data, i.ItemId, null, have.GetValueOrDefault(i.ItemId), i.Count, i.FoundInRaid)).ToArray();
            if (lines.All(l => l.Have == 0)) continue;
            var ready = lines.All(l => l.Have >= l.Need);
            var missing = lines.Where(l => l.Have < l.Need).Select(l => $"{l.Need - l.Have}× {l.Name}").ToArray();
            var cost = string.Join(", ", step.Items.Where(i => IsMoney(i.ItemId)).Select(i => Money(i.ItemId, i.Count)));
            build.Add(new QuickWin("build", step.StationId, $"{step.Station} level {step.ToLevel}",
                (ready ? "Everything's in your stash." : "Still need " + string.Join(", ", missing.Take(3)) + (missing.Length > 3 ? $" and {missing.Length - 3} more" : "") + ".")
                + (cost.Length > 0 ? $" Also costs {cost}." : ""),
                ready, lines));
        }

        // What each stash item is for: needed now, needed later, or safe to sell.
        var now = new Dictionary<string, (int Count, List<string> For)>();
        var later = new Dictionary<string, (int Count, List<string> For)>();
        void Need(Dictionary<string, (int Count, List<string> For)> into, string id, int count, string forWhat)
        {
            var cur = into.GetValueOrDefault(id, (0, new List<string>()));
            if (!cur.Item2.Contains(forWhat)) cur.Item2.Add(forWhat);
            into[id] = (cur.Item1 + count, cur.Item2);
        }
        foreach (var t in open)
        {
            if (!data.Tasks.TryGetValue(t.Id, out var task)) continue;
            foreach (var o in task.Objectives.Where(o => o.Type == "giveItem" && o.ItemIds.Length > 0))
            {
                var need = o.Count - Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id));
                if (need <= 0) continue;
                var into = t.Status == "locked" ? later : now;
                if (o.ItemIds.Length == 1) Need(into, o.ItemIds[0], need, t.Name);
                // "Any of" hand-ins only claim the stash items they'd actually use.
                else foreach (var (id, n) in PickAnyOf(data, o.ItemIds, have, need, reserved)) Need(into, id, n, t.Name);
            }
        }
        foreach (var station in data.Stations.Values)
        {
            var built = p.Hideout.GetValueOrDefault(station.Id);
            foreach (var level in station.Levels.Where(l => l.Level > built))
            {
                foreach (var r in level.Items) Need(level.Level == built + 1 ? now : later, r.ItemId, r.Count, $"{station.Name} L{level.Level}");
            }
        }
        foreach (var x in extra) Need(later, x.ItemId, x.Count, x.For);

        var rows = new List<StashRow>();
        var myLevel = KnownLevel(p, ComputeFloors(data, p));
        foreach (var (id, count) in have)
        {
            if (count <= 0 || !data.Items.TryGetValue(id, out var item)) continue;
            var n = now.GetValueOrDefault(id, (0, new List<string>()));
            var l = later.GetValueOrDefault(id, (0, new List<string>()));
            var keep = Math.Min(count, p.Keep.GetValueOrDefault(id));
            // Cases in the stash are holding the rest of it; they're never offered for selling.
            var storage = item.Types.Contains("container");
            var spare = storage ? 0 : Math.Max(0, count - n.Item1 - l.Item1 - keep);
            var bucket = n.Item1 > 0 ? "now" : l.Item1 > 0 ? "later" : spare == 0 ? "keep" : "sell";
            var value = UnitPrice(data, item);
            var fleaOpen = !item.NoFlea && item.Avg24hPrice is > 0 && !(myLevel is { } lvl && lvl < item.MinLevelForFlea);
            var traderBetter = !fleaOpen || item.BestTraderPrice >= (item.Avg24hPrice ?? 0) * 0.85;
            var forWhat = n.Item2.Concat(l.Item2).Take(6).ToList();
            if (keep > 0) forWhat.Insert(0, keep >= count ? "Locked" : $"Locked ×{keep}");
            else if (storage && bucket == "keep") forWhat.Insert(0, "Storage");
            rows.Add(new StashRow(
                id, item.Name, item.ShortName, item.IconLink, item.BackgroundColor, count, n.Item1, l.Item1,
                forWhat.ToArray(), bucket, value,
                traderBetter ? data.TraderName(item.BestTraderId) : "Flea market",
                traderBetter ? item.BestTraderPrice : item.Avg24hPrice ?? 0,
                keep, spare));
        }

        var ordered = rows
            .OrderBy(r => r.Bucket switch { "now" => 0, "later" => 1, "keep" => 2, _ => 3 })
            .ThenByDescending(r => r.SellPrice * r.Count)
            .ToArray();
        var surplusValue = rows.Where(r => r.Bucket == "sell").Sum(r => r.SellPrice * r.Spare);

        return new StashPlan(
            stash.ScannedAt,
            stash.Pages.Count,
            handIn.OrderByDescending(w => w.Ready).ThenByDescending(w => w.Items.Sum(i => Math.Min(i.Have, i.Need)) / (double)w.Items.Sum(i => i.Need)).ToArray(),
            build.OrderByDescending(w => w.Ready).ToArray(),
            ordered,
            surplusValue);
    }

    private static MoneyItem[] Money(GameDataSnapshot data, ModeProgress p)
    {
        return data.Items.Values
            .Where(i => !i.NoFlea && i.Avg24hPrice is > 0 && !i.Types.Any(SkipMoneyTypes.Contains))
            .Select(i =>
            {
                var flea = i.Avg24hPrice!.Value;
                var traderBetter = i.BestTraderPrice >= flea * 0.85 || (p.Level is { } lvl && lvl < i.MinLevelForFlea);
                return new MoneyItem(
                    i.Id, i.Name, i.IconLink, flea, flea / i.Slots, i.Slots,
                    data.TraderName(i.BestTraderId), i.BestTraderPrice,
                    traderBetter ? "trader" : "flea",
                    i.MinLevelForFlea);
            })
            .OrderByDescending(m => m.PerSlot)
            .Take(40)
            .ToArray();
    }

    /// <summary>Best guess at what one of this item costs, in roubles.</summary>
    public static long UnitPrice(GameDataSnapshot data, ItemInfo item)
    {
        if (item.Id == Roubles) return 1;
        if (item.Id is Dollars or Euros) return item.CheapestTraderBuyPrice ?? item.BasePrice;
        return item.Avg24hPrice ?? item.LastLowPrice ?? (item.BestTraderPrice > 0 ? item.BestTraderPrice : item.BasePrice);
    }
}
