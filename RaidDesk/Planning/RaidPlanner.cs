using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

/// <summary>What the raid plan aims for: finishing the most quests quickly, Kappa, or your story ending.</summary>
public enum RaidGoal { Quick, Kappa, Story }

/// <param name="Finishes">Everything this quest still needs from a raid can be done on this map.</param>
/// <param name="MissingKeys">Names of keys it needs here that aren't in your stash scan (empty without a scan).</param>
public sealed record RaidPick(
    string TaskId, string Name, string Trader, string Status, int? Percent, bool Kappa, double Score, bool Finishes, string[] Why, string[] MissingKeys);

/// <param name="Picks">The 3 to 6 quests that fit together best on this map (fewer when there aren't that many).</param>
/// <param name="Others">Every other quest with work here, best first.</param>
/// <param name="Raidable">False for maps not worth suggesting (tutorial, wrong Ground Zero for your level, no extracts known); listed in case you're on one.</param>
public sealed record RaidSuggestion(string MapName, string[] MapIds, double Score, RaidPick[] Picks, RaidPick[] Others, bool Raidable = true);

/// <summary>Quests your story path names, the maps its unfinished chapters send you to, and quests your picked ending says not to finish.</summary>
public sealed record StoryFocus(HashSet<string> TaskIds, HashSet<string> MapNames, HashSet<string> Avoid);

/// <summary>Suggests a map and a handful of quests for one raid, instead of everything that has work there.</summary>
public static class RaidPlanner
{
    public const int Most = 6;
    public const int Fewest = 3;

    // Done at a trader or a workbench, not in a raid.
    private static readonly HashSet<string> NotRaidWork = ["giveItem", "giveQuestItem", "buildWeapon"];

    private sealed record Candidate(RaidPick Pick, TaskInfo Task, Vec3[] Spots);

    public static RaidSuggestion[] Suggest(
        GameDataSnapshot d, ModeProgress p, RaidGoal goal, IReadOnlyDictionary<string, int>? stash = null, StoryFocus? story = null)
    {
        var views = Planner.Tasks(d, p).Where(t => t.Status is "active" or "available").ToArray();
        var wanted = goal switch
        {
            RaidGoal.Kappa => WithPrerequisites(d, d.Tasks.Values.Where(t => t.Kappa).Select(t => t.Id)),
            RaidGoal.Story => WithPrerequisites(d, story?.TaskIds ?? []),
            _ => null,
        };
        var level = p.Level ?? Planner.ComputeFloors(d, p).Level;

        var result = new List<RaidSuggestion>();
        foreach (var maps in d.Maps.Values.GroupBy(m => m.Name))
        {
            var ids = maps.Select(m => m.Id).ToHashSet();
            var all = views.Select(v => Rate(d, p, v, ids, goal, wanted, stash)).OfType<Candidate>()
                .Select(c => Avoided(c) ? c with { Pick = c.Pick with { Why = ["your ending says not to finish this", .. c.Pick.Why] } } : c)
                .OrderByDescending(c => c.Pick.Score).ThenBy(c => c.Pick.Name).ToList();
            if (all.Count == 0) continue;
            var (picks, value) = Choose(all.Where(c => !Avoided(c)).ToList());
            if (goal == RaidGoal.Story && story?.MapNames.Contains(maps.Key) == true) value *= 1.25;
            result.Add(new RaidSuggestion(maps.Key, [.. ids], Math.Round(value, 1),
                [.. picks.Select(c => c.Pick)], [.. all.Where(c => !picks.Contains(c)).Select(c => c.Pick)],
                Playable(maps.Key, level) && maps.Any(m => m.Extracts.Length > 0)));
        }
        return [.. result.OrderByDescending(r => r.Raidable).ThenByDescending(r => r.Score).ThenBy(r => r.MapName)];

        bool Avoided(Candidate c) => story?.Avoid.Contains(c.Task.Id) == true;
    }

    /// <summary>Tutorial maps can't be raided, and Ground Zero has one version up to level 20 and one from 21.</summary>
    private static bool Playable(string name, int level) =>
        !name.Contains("Tutorial", StringComparison.OrdinalIgnoreCase)
        && !(name == "Ground Zero" && level >= 21)
        && !(name == "Ground Zero 21+" && level < 21);

    private static Candidate? Rate(GameDataSnapshot d, ModeProgress p, TaskView v, HashSet<string> mapIds,
        RaidGoal goal, HashSet<string>? wanted, IReadOnlyDictionary<string, int>? stash)
    {
        var task = d.Tasks[v.Id];
        var open = task.Objectives
            .Where(o => !o.Optional && !task.IsHidden(o.Id) && !NotRaidWork.Contains(o.Type) && !ArenaQuests.IsArenaObjective(o.Description))
            .Where(o => p.Objectives.GetValueOrDefault(o.Id) < o.Count)
            .ToArray();
        string[] MapsOf(TaskObjective o) => [.. o.MapIds.Concat(o.Zones.Select(z => z.MapId)).Where(m => m.Length > 0)];
        var tied = open.Where(o => MapsOf(o).Any(mapIds.Contains)).ToArray();
        if (tied.Length == 0) return null;
        var here = open.Where(o => MapsOf(o) is var maps && (maps.Length == 0 || maps.Any(mapIds.Contains))).ToArray();

        var why = new List<string>();
        var score = 10.0;
        var finishes = here.Length == open.Length;
        if (finishes) { score += 30; why.Add("can finish here"); }

        var share = v.Percent is { } pct ? pct / 100.0
            : v.Objectives.Where(o => !o.Optional).Select(o => (double)o.Done / Math.Max(1, o.Count)).DefaultIfEmpty(0).Average();
        score += 20 * share;
        if (share >= 0.5) why.Add($"{(int)Math.Round(share * 100)}% done");

        if (v.Unlocks > 0)
        {
            score += Math.Min(v.Unlocks, 20);
            why.Add($"opens {v.Unlocks} later quest{(v.Unlocks == 1 ? "" : "s")}");
        }
        score -= 4 * (here.Length - 1);
        score -= Math.Min(15, here.Where(o => o.Count > 1).Sum(o => o.Count - p.Objectives.GetValueOrDefault(o.Id)));

        var missing = stash == null ? []
            : QuestGuide.For(d, task, p.Objectives, mapIds).Keys.Where(k => stash.GetValueOrDefault(k.Id) == 0).Select(k => k.Name).ToArray();
        score -= Math.Min(24, 8 * missing.Length);

        if (v.Status == "available") { score -= 12; why.Add($"accept from {v.Trader} first"); }

        score = Math.Max(1, score);
        if (wanted != null)
        {
            var fits = wanted.Contains(v.Id);
            score *= goal == RaidGoal.Kappa ? (fits ? 1.6 : 0.4) : (fits ? 2 : 0.6);
            if (fits) why.Insert(0, goal == RaidGoal.Story ? "on your story path" : v.Kappa ? "Kappa" : "leads to Kappa");
        }

        var spots = tied.SelectMany(o => o.Zones).Where(z => mapIds.Contains(z.MapId)).Select(z => z.Position).ToArray();
        return new Candidate(
            new RaidPick(v.Id, v.Name, v.Trader, v.Status, v.Percent, v.Kappa, Math.Round(score, 1), finishes, [.. why], missing), task, spots);
    }

    /// <summary>The best set, trying each of the top quests as the first one: a lone good quest far away shouldn't decide the raid.</summary>
    private static (List<Candidate> Picks, double Value) Choose(List<Candidate> all) =>
        all.Count == 0 ? ([], 0) : all.Take(8).Select(first => ChooseFrom(first, all)).MaxBy(x => x.Value);

    /// <summary>Adds whichever quest is worth most next, counting how close it is to the ones already picked.</summary>
    private static (List<Candidate> Picks, double Value) ChooseFrom(Candidate first, List<Candidate> all)
    {
        List<Candidate> picks = [first];
        var left = all.Where(c => c != first).ToList();
        var total = first.Pick.Score;
        while (picks.Count < Most)
        {
            left.RemoveAll(c => picks.Any(x => Excludes(x.Task, c.Task)));
            if (left.Count == 0) break;
            var (next, value) = left.Select(c => (c, value: c.Pick.Score + Closeness(c, picks))).MaxBy(x => x.value);
            if (picks.Count >= Fewest && value < 0.4 * picks.Max(x => x.Pick.Score)) break;
            picks.Add(next);
            left.Remove(next);
            total += value;
        }
        return (picks, total);
    }

    private static double Closeness(Candidate c, List<Candidate> picks)
    {
        var there = picks.SelectMany(x => x.Spots).ToArray();
        if (c.Spots.Length == 0 || there.Length == 0) return 0;
        var nearest = c.Spots.Min(a => there.Min(b => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z))));
        return 15 * Math.Max(0, 1 - nearest / 300);
    }

    private static bool Excludes(TaskInfo a, TaskInfo b) =>
        a.FailsWhen.Any(f => f.TaskId == b.Id) || b.FailsWhen.Any(f => f.TaskId == a.Id);

    /// <summary>These quests and everything that has to be done before them.</summary>
    private static HashSet<string> WithPrerequisites(GameDataSnapshot d, IEnumerable<string> ids)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(ids);
        while (stack.TryPop(out var id))
        {
            if (!d.Tasks.TryGetValue(id, out var t) || !seen.Add(id)) continue;
            // A quest that must fail isn't one to work on.
            foreach (var r in t.TaskRequirements.Where(r => !r.Statuses.All(s => s == "failed"))) stack.Push(r.TaskId);
        }
        return seen;
    }
}
