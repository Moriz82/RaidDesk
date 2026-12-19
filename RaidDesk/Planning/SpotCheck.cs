using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

/// <summary>One objective a screenshot was taken at.</summary>
public sealed record SpotHit(string TaskId, string Task, string ObjectiveId, string Text, string Spot, double Distance, int Before, int After, int Count);

/// <summary>
/// What a screenshot in a raid did: ticked one objective (<see cref="Done"/>, plus a "locate" objective at the same
/// place of the same quest), or found several objectives that close together that it can't tell which you meant
/// (<see cref="Choices"/>), or nothing.
/// </summary>
public sealed record SpotResult(DateTimeOffset At, string MapId, SpotHit[] Done, SpotHit[] Choices);

/// <summary>
/// "Press the screenshot key on an objective to tick it off." Only when you're standing on the spot: within
/// <see cref="Reach"/> metres of its centre and <see cref="Climb"/> metres of its height, for an objective of a
/// quest you're running that's done at a place (go to, mark, plant, pick up, use). If two objectives are about as
/// close as each other it ticks neither and asks.
/// </summary>
public static class SpotCheck
{
    public const double Reach = 3.0;
    public const double Climb = 2.5;
    public const double Clear = 1.5; // the nearest must be this much closer than the next one to count on its own

    private static readonly HashSet<string> AtPlace = ["visit", "mark", "plantItem", "plantQuestItem", "findQuestItem", "useItem"];

    public static string SpotKey(Vec3 p) => $"{Math.Round(p.X, 1)},{Math.Round(p.Z, 1)}";

    public static SpotResult? Check(GameDataSnapshot d, ModeProgress p, PlayerPosition pos)
    {
        if (pos.MapId == null || !d.Maps.TryGetValue(pos.MapId, out var map)) return null;
        var sameMap = d.Maps.Values.Where(m => m.Name == map.Name).Select(m => m.Id).ToHashSet();
        var active = Planner.Tasks(d, p).Where(t => t.Status == "active").Select(t => t.Id).ToHashSet();

        var near = new List<SpotHit>();
        foreach (var id in active)
        {
            var task = d.Tasks[id];
            foreach (var o in task.Objectives)
            {
                if (!AtPlace.Contains(o.Type) || task.IsHidden(o.Id)) continue;
                var before = p.Objectives.GetValueOrDefault(o.Id);
                if (before >= o.Count) continue;
                var used = p.SpotsDone.GetValueOrDefault(o.Id) ?? [];
                SpotHit? best = null;
                foreach (var z in o.Zones.Where(z => sameMap.Contains(z.MapId)))
                {
                    var key = SpotKey(z.Position);
                    if (used.Contains(key)) continue;
                    var flat = Math.Sqrt((z.Position.X - pos.X) * (z.Position.X - pos.X) + (z.Position.Z - pos.Z) * (z.Position.Z - pos.Z));
                    if (flat > Reach || Math.Abs(z.Position.Y - pos.Y) > Climb) continue;
                    if (best != null && flat >= best.Distance) continue;
                    // Several places for one objective with a count over 1 ("mark 3 of these") count one each;
                    // otherwise being there does the whole objective.
                    var multi = o.Count > 1 && o.Zones.Length > 1;
                    best = new SpotHit(task.Id, task.Name, o.Id, o.Description, key, Math.Round(flat, 1), before, multi ? before + 1 : o.Count, o.Count);
                }
                if (best != null) near.Add(best);
            }
        }
        if (near.Count == 0) return null;

        near.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        var first = near[0];
        var rivals = near.Skip(1).Where(h => h.Distance - first.Distance < Clear).ToList();
        if (rivals.Count == 0) return new SpotResult(pos.At, pos.MapId, [first], []);
        // One quest's "locate the place" objectives next to its one thing to do there are all done by being there.
        List<SpotHit> all = [first, .. rivals];
        if (all.All(h => h.TaskId == first.TaskId) && all.Count(h => !IsVisit(d, h)) <= 1)
            return new SpotResult(pos.At, pos.MapId, [.. all], []);
        return new SpotResult(pos.At, pos.MapId, [], [.. all]);
    }

    private static bool IsVisit(GameDataSnapshot d, SpotHit h) =>
        d.Tasks[h.TaskId].Objectives.FirstOrDefault(o => o.Id == h.ObjectiveId)?.Type == "visit";
}
