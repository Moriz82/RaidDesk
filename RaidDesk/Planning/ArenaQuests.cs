using System.Text.RegularExpressions;
using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

/// <summary>One quest objective that's done in Arena. Have counts matches RaidDesk saw after the quest was running.</summary>
public sealed record ArenaGoal(string Id, string Text, string Kind, string[] Modes, int Need, int Have, bool Done, bool CountsNow);

public sealed record ArenaQuest(string Id, string Name, string Trader, string Status, ArenaGoal[] Goals, string[] Blockers, DateTimeOffset? Since);

public sealed record ArenaPlan(ArenaQuest[] Running, ArenaQuest[] Next, string Hint);

/// <summary>
/// EFT quests with objectives done in Arena (Ref's "[PVP ZONE]" quests: "Win a match in CheckPoint or LastHero mode",
/// "Eliminate enemies in Arena"). Arena's logs give each match's mode and whether it finished; wins and kills
/// only come from what you mark on a match.
/// </summary>
public static partial class ArenaQuests
{
    // Case-sensitive on purpose: EFT quests say "checkpoint" / "Emercom Checkpoint" for places; Arena modes are "CheckPoint".
    [GeneratedRegex(@"\b(?:Team ?Fight|Blast ?Gang|CheckPoint|Last ?Hero|Shoot ?Out)\b")]
    private static partial Regex ModeRx();

    [GeneratedRegex(@"\b(?:match|matches|mode)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MatchWordRx();

    [GeneratedRegex(@"\bin (?:any game mode in )?Arena\b", RegexOptions.IgnoreCase)]
    private static partial Regex InArenaRx();

    [GeneratedRegex(@"^Win (?<n>a|an|one|two|three|four|five|six|\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WinCountRx();

    public static bool IsArenaObjective(string text) =>
        InArenaRx().IsMatch(text) || (ModeRx().IsMatch(text) && MatchWordRx().IsMatch(text));

    /// <summary>Modes an objective names; empty means any mode counts.</summary>
    public static string[] ModesIn(string text) => ModeRx().Matches(text).Select(m => NormalizeMode(m.Value)).Distinct().ToArray();

    /// <summary>"Last Hero", "LastHero" and "SniperPointRND"-style log names, made comparable.</summary>
    public static string NormalizeMode(string mode)
    {
        var s = mode.Replace(" ", "");
        foreach (var known in new[] { "TeamFight", "BlastGang", "CheckPoint", "LastHero", "ShootOut" })
        {
            if (s.Equals(known, StringComparison.OrdinalIgnoreCase)) return known;
        }
        return s;
    }

    public static string KindOf(string text)
    {
        var t = text.TrimStart();
        if (t.StartsWith("Win", StringComparison.OrdinalIgnoreCase)) return "win";
        if (t.StartsWith("Play", StringComparison.OrdinalIgnoreCase)) return "play";
        if (t.StartsWith("Eliminate", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Kill", StringComparison.OrdinalIgnoreCase)) return "kills";
        return "other";
    }

    public static int NeedOf(string kind, string text, int count)
    {
        if (kind == "kills") return Math.Max(1, count);
        if (kind != "win") return 1;
        var m = WinCountRx().Match(text.TrimStart());
        if (!m.Success) return 1;
        return m.Groups["n"].Value.ToLowerInvariant() switch
        {
            "a" or "an" or "one" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            var n => int.TryParse(n, out var v) ? Math.Max(1, v) : 1,
        };
    }

    public static bool Counts(string[] goalModes, string? matchMode) =>
        matchMode != null && (goalModes.Length == 0 || goalModes.Contains(NormalizeMode(matchMode)));

    public static ArenaPlan Build(GameDataSnapshot data, ModeProgress p, ArenaMatch[] matches, ArenaMatch? current)
    {
        var tasks = Planner.Tasks(data, p);
        var byId = tasks.ToDictionary(t => t.Id);
        var arenaIds = tasks.Where(t => t.Objectives.Any(o => IsArenaObjective(o.Text))).Select(t => t.Id).ToHashSet();

        ArenaQuest Describe(TaskView t)
        {
            DateTimeOffset? since = t.Status == "active" && p.Tasks.TryGetValue(t.Id, out var tp) && tp.Status == "active" ? tp.At : null;
            var goals = t.Objectives.Where(o => IsArenaObjective(o.Text)).Select(o =>
            {
                var kind = KindOf(o.Text);
                var modes = ModesIn(o.Text);
                var need = NeedOf(kind, o.Text, o.Count);
                var after = since == null ? [] : matches.Where(m => m.EndedAt >= since && Counts(modes, m.Mode)).ToArray();
                var seen = kind switch
                {
                    "play" => after.Count(m => m.Finished),
                    "win" => after.Count(m => m.Result == "win"),
                    "kills" => after.Sum(m => m.Kills ?? 0),
                    _ => 0,
                };
                var have = Math.Min(need, Math.Max(seen, o.Done));
                return new ArenaGoal(o.Id, o.Text, kind, modes, need, have, have >= need, Counts(modes, current?.Mode));
            }).ToArray();
            return new ArenaQuest(t.Id, t.Name, t.Trader, t.Status, goals, t.Blockers, since);
        }

        var running = tasks.Where(t => t.Status == "active" && arenaIds.Contains(t.Id)).Select(Describe).ToArray();

        // What to pick up: startable Arena quests, and startable quests that open one (Ref's "Arena Business").
        var opens = data.Tasks.Values
            .Where(t => arenaIds.Contains(t.Id))
            .SelectMany(t => t.TaskRequirements.Select(r => r.TaskId))
            .ToHashSet();
        var next = tasks
            .Where(t => t.Status == "available" && (arenaIds.Contains(t.Id) || opens.Contains(t.Id)))
            .OrderByDescending(t => arenaIds.Contains(t.Id))
            .Take(3)
            .Select(Describe)
            .ToArray();

        return new ArenaPlan(running, next, Hint(data, byId, arenaIds, running, next, current));
    }

    private static string Hint(GameDataSnapshot data, Dictionary<string, TaskView> byId, HashSet<string> arenaIds,
        ArenaQuest[] running, ArenaQuest[] next, ArenaMatch? current)
    {
        var mode = current != null ? Arena(current.Mode) : null;
        if (running.Length == 0)
        {
            if (next.Length == 0) return "None of your EFT quests use Arena right now.";
            var first = next[0];
            var opened = data.Tasks.Values
                .Where(t => arenaIds.Contains(t.Id) && t.TaskRequirements.Any(r => r.TaskId == first.Id))
                .Select(t => byId.GetValueOrDefault(t.Id))
                .FirstOrDefault(t => t != null);
            var then = opened == null ? "" :
                $" That opens {opened.Name}: {Lower(opened.Objectives.First(o => IsArenaObjective(o.Text)).Text)}.";
            return $"Arena matches don't count for any EFT quest you're running. Start {first.Name} at {first.Trader} in EFT first.{then}";
        }

        var open = running.SelectMany(q => q.Goals.Where(g => !g.Done).Select(g => (q, g))).ToArray();
        if (open.Length == 0) return "Your Arena quest objectives look done. Hand them in at the trader in EFT.";
        if (mode == null)
        {
            return $"Arena matches count for {Plural(running.Length, "quest")} you're running.";
        }
        var counting = open.Where(x => x.g.CountsNow).ToArray();
        if (counting.Length > 0)
        {
            return $"This {mode} match counts for " + string.Join("; ", counting.Select(x => $"{x.q.Name} ({Lower(x.g.Text)})")) + ".";
        }
        var wanted = open.SelectMany(x => x.g.Modes).Distinct().ToArray();
        return $"This {mode} match doesn't count for your Arena quests. They need {string.Join(" or ", wanted)}.";
    }

    private static string Arena(string mode) => mode.EndsWith("RND", StringComparison.Ordinal) ? mode[..^3] : mode;
    private static string Lower(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;
    private static string Plural(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
}
