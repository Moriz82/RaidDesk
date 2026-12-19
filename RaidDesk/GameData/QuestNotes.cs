using System.Text.Json;
using System.Text.RegularExpressions;

namespace RaidDesk.GameData;

/// <summary>
/// Hand-checked notes for one quest, from reading its wiki page against tarkov.dev's data (GameData\quest-notes.json).
/// </summary>
public sealed record QuestNote
{
    /// <summary>The quest's name, for people reading the file.</summary>
    public string? Name { get; init; }

    /// <summary>How to do it, in a few short steps.</summary>
    public string[]? HowTo { get; init; }

    /// <summary>What not to do, beyond what the game data says.</summary>
    public string[]? Warnings { get; init; }

    /// <summary>
    /// Objectives not to send you to: "objectiveId" hides the objective everywhere, "objectiveId@Map name" only its
    /// spots on that map (the data puts some where the quest isn't done).
    /// </summary>
    public string[]? Hide { get; init; }

    /// <summary>
    /// The wiki pictures for a spot ("objectiveId:spot", spots numbered per map like /api/map), best first:
    /// a piece of the caption, or "#n" for the nth picture (from 0). An empty list means none of them shows it.
    /// </summary>
    public Dictionary<string, string[]>? Photos { get; init; }
}

public static partial class QuestNotes
{
    private static readonly Lazy<IReadOnlyDictionary<string, QuestNote>> Loaded = new(() => Load(Path.Combine(AppContext.BaseDirectory, "GameData", "quest-notes.json")));

    public static IReadOnlyDictionary<string, QuestNote> All => Loaded.Value;

    public static QuestNote? For(string taskId) => All.GetValueOrDefault(taskId);

    public static IReadOnlyDictionary<string, QuestNote> Load(string file)
    {
        try
        {
            if (!File.Exists(file)) return new Dictionary<string, QuestNote>();
            var doc = JsonSerializer.Deserialize<Dictionary<string, QuestNote>>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc ?? new Dictionary<string, QuestNote>();
        }
        catch (Exception)
        {
            return new Dictionary<string, QuestNote>(); // a broken file just means no notes
        }
    }

    /// <summary>The snapshot with the notes' hidden objectives and spots taken out.</summary>
    public static GameDataSnapshot Apply(GameDataSnapshot d, IReadOnlyDictionary<string, QuestNote>? notes = null)
    {
        notes ??= All;
        if (notes.Count == 0) return d;
        var tasks = new Dictionary<string, TaskInfo>(d.Tasks);
        foreach (var (id, note) in notes)
        {
            if (note.Hide is not { Length: > 0 } hide || !tasks.TryGetValue(id, out var task)) continue;
            var hidden = new HashSet<string>(task.HiddenObjectives ?? []);
            var objectives = task.Objectives.Select(o =>
            {
                foreach (var h in hide)
                {
                    var at = h.IndexOf('@');
                    var oid = at < 0 ? h : h[..at];
                    if (oid != o.Id) continue;
                    if (at < 0) { hidden.Add(o.Id); continue; }
                    var mapName = h[(at + 1)..];
                    o = o with
                    {
                        Zones = o.Zones.Where(z => !string.Equals(d.MapName(z.MapId), mapName, StringComparison.OrdinalIgnoreCase)).ToArray(),
                        MapIds = o.MapIds.Where(m => !string.Equals(d.MapName(m), mapName, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    };
                }
                return o;
            }).ToArray();
            tasks[id] = task with { Objectives = objectives, HiddenObjectives = [.. hidden] };
        }
        return new GameDataSnapshot
        {
            Mode = d.Mode,
            FetchedAt = d.FetchedAt,
            Tasks = tasks,
            Traders = d.Traders,
            Stations = d.Stations,
            Items = d.Items,
            Maps = d.Maps,
        };
    }

    /// <summary>
    /// The pictures a note picks for a spot, as indexes into the page's pictures. Null when the note says nothing.
    /// Spots are numbered per map, so "objectiveId:spot@Map name" picks for one map and wins over "objectiveId:spot".
    /// </summary>
    public static int[]? PhotoPicks(QuestNote? note, string spotKey, IReadOnlyList<WikiImage> images, string? mapName = null)
    {
        if (note?.Photos == null) return null;
        var photos = new Dictionary<string, string[]>(note.Photos, StringComparer.OrdinalIgnoreCase);
        if (!(mapName != null && photos.TryGetValue($"{spotKey}@{mapName}", out var picks)) && !photos.TryGetValue(spotKey, out picks)) return null;
        var result = new List<int>();
        foreach (var p in picks)
        {
            int i;
            if (NumberRx().Match(p) is { Success: true } m) i = int.Parse(m.Groups[1].Value);
            else i = Enumerable.Range(0, images.Count).FirstOrDefault(k => images[k].Caption.Contains(p, StringComparison.OrdinalIgnoreCase), -1);
            if (i >= 0 && i < images.Count && !result.Contains(i)) result.Add(i);
        }
        return [.. result];
    }

    /// <summary>Whether a warning is about failing the quest (shown up front) rather than a tip.</summary>
    public static bool SaysFail(string warning) => FailRx().IsMatch(warning);

    [GeneratedRegex(@"^#(\d+)$")]
    private static partial Regex NumberRx();

    [GeneratedRegex(@"\bfail(s|ed|ing)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex FailRx();
}
