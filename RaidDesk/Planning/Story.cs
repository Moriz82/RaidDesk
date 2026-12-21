using System.Text.Json.Nodes;
using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

public sealed record StoryItem(string Name, string? ItemId, string IconLink, string Bg, int Count, bool FoundInRaid, string For, int Have);

/// <summary>
/// The 1.0 storyline and its four endings. tarkov.dev doesn't publish this, so it ships with RaidDesk as
/// GameData\story.json, compiled from the official wiki (sources inside the file).
/// </summary>
public sealed class StoryData
{
    public static readonly string[] Endings = ["savior", "fallen", "debtor", "survivor"];

    private readonly JsonObject? _doc;

    public StoryData()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "GameData", "story.json");
        try
        {
            if (File.Exists(file)) _doc = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch (Exception)
        {
            _doc = null; // a broken file just means no story page
        }
    }

    public StoryData(JsonObject doc) => _doc = doc;

    public JsonObject? Doc => _doc;

    private IEnumerable<JsonObject> Chapters => (_doc?["chapters"] as JsonArray)?.OfType<JsonObject>() ?? [];

    /// <summary>Every chapter's id and name, as the game's Story tab shows them.</summary>
    public IEnumerable<(string Id, string Name)> ChapterNames() =>
        Chapters.Select(c => ((string?)c["id"], (string?)c["name"]))
            .Where(c => c.Item1 != null && c.Item2 != null)
            .Select(c => (c.Item1!, c.Item2!));

    private JsonObject? Ending(string id) =>
        (_doc?["endings"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => (string?)e["id"] == id);

    /// <summary>
    /// Chapters whose items an ending needs (all of them when no ending is picked). Chapters marked
    /// <c>optionalFor</c> that ending are skipped: Debtor needs only 2 major evidence items, not every chapter.
    /// </summary>
    public IEnumerable<JsonObject> ChaptersFor(string? ending) => Chapters.Where(c =>
    {
        if ((bool?)c["optional"] == true) return false;
        if (ending == null) return true;
        if (c["optionalFor"] is JsonArray skip && skip.Any(e => (string?)e == ending)) return false;
        if (c["endings"] is not JsonArray list || list.Count == 0) return true;
        return list.Any(e => (string?)e == ending);
    });

    /// <summary>Your decisions, with the chosen ending's planned choices filling in the ones you haven't marked.</summary>
    public Dictionary<string, string> PlannedDecisions(string? ending, IReadOnlyDictionary<string, string> made)
    {
        var result = new Dictionary<string, string>();
        foreach (var c in (ending == null ? null : Ending(ending)?["choices"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if ((string?)c["decision"] is { } d && (string?)c["option"] is { } o) result[d] = o;
        }
        foreach (var (d, o) in made) result[d] = o;
        return result;
    }

    /// <summary>
    /// Items still to hand in for the chosen ending: its own items plus those of chapters you haven't finished.
    /// Item names are matched to tarkov.dev items by their exact English name.
    /// </summary>
    public List<StoryItem> ItemsFor(GameDataSnapshot data, ModeProgress p, IReadOnlyDictionary<string, int>? stash = null)
    {
        var result = new List<StoryItem>();
        var ending = p.Story.Ending;
        if (ending == null || _doc == null) return result;

        var byName = ItemsByName(data);
        var decisions = PlannedDecisions(ending, p.Story.Decisions);
        void Add(JsonNode? items, string forWhat, bool isEnding)
        {
            foreach (var it in (items as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                var name = ((string?)it["name"])?.Trim();
                if (string.IsNullOrEmpty(name) || !Applies(it, ending, decisions)) continue;
                var count = it["count"] is JsonValue v && v.TryGetValue<int>(out var n) ? Math.Max(1, n) : 1;
                var fir = (bool?)it["fir"] == true;
                var item = byName.GetValueOrDefault(name.ToLowerInvariant());
                var shown = item?.Name ?? name;

                // An ending repeating a hand-in its chapter already lists is the same hand-in, not a second one.
                // Chapters listing the same item are separate (a Labs keycard is used up on every entry).
                var same = isEnding ? result.FindIndex(r => r.Name == shown && r.Count == count && r.FoundInRaid == fir) : -1;
                if (same >= 0)
                {
                    result[same] = result[same] with { For = $"{result[same].For}, {forWhat}" };
                    continue;
                }
                result.Add(new StoryItem(shown, item?.Id, item?.IconLink ?? "", item?.BackgroundColor ?? "default",
                    count, fir, forWhat, item != null && stash != null ? stash.GetValueOrDefault(item.Id) : 0));
            }
        }

        foreach (var c in ChaptersFor(ending))
        {
            var id = (string?)c["id"] ?? "";
            if (p.Story.Chapters.GetValueOrDefault(id) == "completed") continue;
            Add(c["items"], (string?)c["name"] ?? id, isEnding: false);
        }
        Add(Ending(ending)?["items"], $"{Label(ending)} ending", isEnding: true);
        return result;
    }

    /// <summary>
    /// Whether a chapter item is needed on this path. Items can name the endings they're for
    /// (<c>"endings": ["debtor"]</c>) and a decision they depend on
    /// (<c>"when": {"decision": "armored-case", "options": ["keep-case"], "ifUnknown": false}</c>).
    /// <paramref name="decisions"/> is what you picked plus your ending's plan (<see cref="PlannedDecisions"/>);
    /// when neither says, the item counts only if <c>ifUnknown</c> is true.
    /// </summary>
    public static bool Applies(JsonObject item, string? ending, IReadOnlyDictionary<string, string> decisions)
    {
        if (ending != null && item["endings"] is JsonArray endings && endings.Count > 0
            && !endings.Any(e => (string?)e == ending))
        {
            return false;
        }

        var conditions = item["when"] switch
        {
            JsonArray list => list.OfType<JsonObject>().ToArray(),
            JsonObject one => [one],
            _ => [],
        };
        foreach (var w in conditions)
        {
            var decision = (string?)w["decision"];
            if (decision == null) continue;
            if (!decisions.TryGetValue(decision, out var picked))
            {
                if ((bool?)w["ifUnknown"] == true) continue;
                return false;
            }
            var allowed = (w["options"] as JsonArray)?.Select(o => (string?)o).ToList() ?? [];
            if ((string?)w["option"] is { } single) allowed.Add(single);
            if (allowed.Count > 0 && !allowed.Contains(picked)) return false;
        }
        return true;
    }

    /// <summary>
    /// What the "story ending" raid goal works on: quests that the ending's requirements and its unfinished chapters
    /// name, and those chapters' maps. A quest named in a "Do NOT ..." line is left out even if another line names it.
    /// With no ending picked, every ending and chapter counts.
    /// </summary>
    public StoryFocus FocusFor(GameDataSnapshot data, ModeProgress p)
    {
        static IEnumerable<string> Texts(JsonNode? list) => (list as JsonArray)?.Select(x => x?.ToString() ?? "") ?? [];
        var ending = p.Story.Ending;
        var chapters = ChaptersFor(ending).Where(c => p.Story.Chapters.GetValueOrDefault((string?)c["id"] ?? "") != "completed").ToArray();
        var endings = ending == null ? Endings.Select(Ending) : [Ending(ending)];
        var lines = chapters.SelectMany(c => Texts(c["objectives"]))
            .Concat(endings.SelectMany(e => Texts(e?["requirements"]))).ToArray();
        var avoid = lines.Where(l => l.StartsWith("Do not ", StringComparison.OrdinalIgnoreCase)).ToArray();
        var follow = lines.Except(avoid).ToArray();
        // Short names ("Debut") turn up in ordinary sentences, so only longer ones count as a mention.
        bool Named(string[] where, TaskInfo t) => t.Name.Length >= 10 && where.Any(l => l.Contains(t.Name, StringComparison.OrdinalIgnoreCase));
        return new StoryFocus(
            data.Tasks.Values.Where(t => Named(follow, t) && !Named(avoid, t)).Select(t => t.Id).ToHashSet(),
            chapters.SelectMany(c => Texts(c["maps"])).ToHashSet(),
            ending == null ? [] : data.Tasks.Values.Where(t => Named(avoid, t)).Select(t => t.Id).ToHashSet());
    }

    /// <summary>The same items as needs for the planner, so they're kept instead of sold.</summary>
    public List<ExtraNeed> NeedsFor(GameDataSnapshot data, ModeProgress p) =>
        ItemsFor(data, p)
            .Where(i => i.ItemId != null)
            .GroupBy(i => (i.ItemId!, i.FoundInRaid))
            .Select(g => new ExtraNeed(g.Key.Item1, g.Sum(i => i.Count), "Story: " + string.Join(", ", g.Select(i => i.For).Distinct()), g.Key.FoundInRaid))
            .ToList();

    public static string Label(string ending) => ending switch
    {
        "savior" => "Savior",
        "fallen" => "Fallen",
        "debtor" => "Debtor",
        "survivor" => "Survivor",
        _ => ending,
    };

    private static Dictionary<string, ItemInfo> ItemsByName(GameDataSnapshot data)
    {
        var map = new Dictionary<string, ItemInfo>();
        foreach (var i in data.Items.Values.Where(i => !i.Types.Contains("preset")))
        {
            map.TryAdd(i.Name.ToLowerInvariant(), i);
        }
        foreach (var i in data.Items.Values.Where(i => !i.Types.Contains("preset")))
        {
            map.TryAdd(i.ShortName.ToLowerInvariant(), i);
        }
        return map;
    }
}
