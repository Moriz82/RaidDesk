using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Logs;

namespace RaidDesk.Planning;

/// <summary>One side of a quest choice and what picking it means for you.</summary>
public sealed record ChoiceOption(
    string TaskId,
    string Name,
    string Trader,
    string Status,
    string[] Rewards,
    string[] Opens,
    string[] Closes,
    int ClosesCount,
    bool ClosesKappa,
    bool ClosesLightkeeper);

/// <summary>Quests that cancel each other: finishing one fails the others.</summary>
public sealed record QuestChoice(string Id, string? Picked, ChoiceOption[] Options);

/// <summary>A quest that only appears after a conversation choice with a trader.</summary>
public sealed record DialogueUnlock(string TaskId, string Name, string Trader, string[] Traders, string Status);

public sealed record ChoicesView(QuestChoice[] Choices, DialogueUnlock[] Dialogue, int HiddenCounterQuests);

/// <summary>
/// Reads the choices out of tarkov.dev's quest data: "fails if that quest is completed" pairs, and what each
/// side unlocks or closes for good further down the quest tree.
/// </summary>
public static class Choices
{
    public static ChoicesView Build(GameDataSnapshot data, ModeProgress p)
    {
        var views = Planner.Tasks(data, p).ToDictionary(t => t.Id);
        bool Visible(string id) => views.ContainsKey(id); // hides the other faction's quests
        string Status(string id) => views.TryGetValue(id, out var v) ? v.Status : "locked";

        // Some quests share a name (two different "Battery Change" quests); tell them apart by what comes before.
        var sharedNames = data.Tasks.Values.Where(t => Visible(t.Id)).GroupBy(t => t.Name)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        string Label(string id)
        {
            var t = data.Tasks[id];
            if (!sharedNames.Contains(t.Name)) return t.Name;
            var before = t.TaskRequirements.Select(r => r.TaskId).Where(data.Tasks.ContainsKey)
                .Select(r => data.Tasks[r].Name).FirstOrDefault();
            return before == null ? t.Name : $"{t.Name} (after {before})";
        }

        // Who depends on whom.
        var dependents = new Dictionary<string, List<(string TaskId, string[] Statuses)>>();
        foreach (var t in data.Tasks.Values)
        {
            foreach (var r in t.TaskRequirements)
            {
                if (!dependents.TryGetValue(r.TaskId, out var list)) dependents[r.TaskId] = list = [];
                list.Add((t.Id, r.Statuses));
            }
        }

        // Mutually exclusive quests, grouped (Chemical Part 4 / Out of Curiosity / Big Customer is one group of three).
        var parent = new Dictionary<string, string>();
        string Find(string x) { while (parent.TryGetValue(x, out var px) && px != x) x = px; return x; }
        void Union(string a, string b) { parent.TryAdd(a, a); parent.TryAdd(b, b); parent[Find(a)] = Find(b); }
        foreach (var t in data.Tasks.Values)
        {
            foreach (var f in t.FailsWhen.Where(f => f.Statuses.Contains("complete") && data.Tasks.ContainsKey(f.TaskId)))
            {
                Union(t.Id, f.TaskId);
            }
        }

        var choices = new List<QuestChoice>();
        foreach (var group in parent.Keys.GroupBy(Find).Select(g => g.Where(Visible).ToArray()).Where(g => g.Length >= 2))
        {
            var options = group.Select(id => Option(data, id, group, dependents, Status, Visible, Label))
                .OrderBy(o => o.Name)
                .ToArray();
            var picked = options.FirstOrDefault(o => o.Status == "completed")?.TaskId
                ?? options.FirstOrDefault(o => o.Status == "active")?.TaskId;
            choices.Add(new QuestChoice(string.Join("|", group.Order()), picked, options));
        }

        var dialogue = data.Tasks.Values
            .Where(t => Visible(t.Id) && (t.Other ?? []).Any(o => o.Type == "dialogue"))
            .Select(t => new DialogueUnlock(t.Id, t.Name, data.TraderName(t.TraderId),
                (t.Other ?? []).Where(o => o.Type == "dialogue").SelectMany(o => o.TraderIds).Select(data.TraderName).Distinct().ToArray(),
                Status(t.Id)))
            .OrderBy(d => d.Trader).ThenBy(d => d.Name)
            .ToArray();

        var hidden = data.Tasks.Values.Count(t => Visible(t.Id) && (t.Other ?? []).Any(o => o.Type == "globalVariable"));

        return new ChoicesView(
            choices
                .OrderBy(c => c.Picked != null ? 1 : 0)
                .ThenBy(c => c.Options.Min(o => o.Status switch { "active" => 0, "available" => 1, "locked" => 2, _ => 3 }))
                .ThenBy(c => c.Options[0].Name)
                .ToArray(),
            dialogue,
            hidden);
    }

    private static ChoiceOption Option(GameDataSnapshot data, string id, string[] group,
        Dictionary<string, List<(string TaskId, string[] Statuses)>> dependents, Func<string, string> status, Func<string, bool> visible,
        Func<string, string> label)
    {
        var task = data.Tasks[id];

        // Picking this fails the other options, and with them everything that needs one of them completed.
        var closed = new HashSet<string>(group.Where(g => g != id));
        var stack = new Stack<string>(closed);
        while (stack.Count > 0)
        {
            foreach (var (dep, statuses) in dependents.GetValueOrDefault(stack.Pop()) ?? [])
            {
                if (statuses.Contains("failed") || dep == id || !closed.Add(dep)) continue;
                stack.Push(dep);
            }
        }
        var closedVisible = closed.Where(visible).Select(c => data.Tasks[c]).ToArray();

        // What it opens: quests needing this one done, and quests needing the other options failed.
        var opens = (dependents.GetValueOrDefault(id) ?? [])
            .Where(d => d.Statuses.Contains("complete") || d.Statuses.Contains("active"))
            .Select(d => d.TaskId)
            .Concat(group.Where(g => g != id).SelectMany(g => (dependents.GetValueOrDefault(g) ?? [])
                .Where(d => d.Statuses.Contains("failed")).Select(d => d.TaskId)))
            .Where(visible)
            .Distinct()
            .Select(label)
            .Distinct()
            .ToArray();

        return new ChoiceOption(
            id,
            label(id),
            data.TraderName(task.TraderId),
            status(id),
            RewardLines(data, task),
            opens,
            closedVisible.OrderByDescending(t => t.Kappa).ThenBy(t => t.Name).Select(t => label(t.Id)).Distinct().Take(12).ToArray(),
            closedVisible.Length,
            closedVisible.Any(t => t.Kappa),
            closedVisible.Any(t => t.Lightkeeper));
    }

    public static string[] RewardLines(GameDataSnapshot data, TaskInfo task)
    {
        var r = task.Rewards;
        if (r == null) return [];
        var lines = new List<string>();
        if (task.Xp > 0) lines.Add($"{task.Xp:N0} XP");
        lines.AddRange(r.Items.Take(6).Select(i => LogWatcher.DescribeStack(data, new ItemStack(i.ItemId, i.Count))));
        lines.AddRange(r.Standing.Where(s => Math.Abs(s.Value) > 0.0001)
            .Select(s => $"{data.TraderName(s.TraderId)} {(s.Value > 0 ? "+" : "")}{s.Value:0.##}"));
        if (r.Offers > 0) lines.Add($"{r.Offers} trader offer{(r.Offers == 1 ? "" : "s")} unlocked");
        if (r.Crafts > 0) lines.Add($"{r.Crafts} craft{(r.Crafts == 1 ? "" : "s")} unlocked");
        lines.AddRange(r.Skills);
        lines.AddRange(r.Traders.Select(t => $"Unlocks {data.TraderName(t)}"));
        return lines.ToArray();
    }
}
