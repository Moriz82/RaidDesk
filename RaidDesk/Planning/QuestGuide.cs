using RaidDesk.GameData;

namespace RaidDesk.Planning;

/// <summary>An item to take into the raid (or hand in), and what for.</summary>
public sealed record GuideItem(string Id, string Name, int Count, string For, bool FoundInRaid = false, string? Icon = null, string? Bg = null);

/// <summary>A condition or warning, with the quest it belongs to (for lists that cover several quests).</summary>
/// <param name="Kind">"quest" for a rule about another quest (not about what you do in a raid).</param>
public sealed record GuideLine(string Text, string? TaskId = null, string? Task = null, string? ObjectiveId = null, string? Kind = null);

/// <summary>
/// What a quest needs before and during the raid, from tarkov.dev's objective data:
/// items to bring (to plant, mark or use), keys, gear to wear or not wear, weapons, conditions (time of day,
/// distance, body part, target), items to hand in, and what fails it.
/// </summary>
public sealed record QuestSetup(
    GuideItem[] Bring,
    GuideItem[] Keys,
    GuideLine[] Wear,
    GuideLine[] Weapon,
    GuideLine[] Conditions,
    GuideItem[] HandIn,
    GuideLine[] Fails,
    string[] Maps)
{
    public bool IsEmpty => Bring.Length == 0 && Keys.Length == 0 && Wear.Length == 0 && Weapon.Length == 0
        && Conditions.Length == 0 && HandIn.Length == 0 && Fails.Length == 0;
}

public static class QuestGuide
{
    /// <summary>
    /// The setup for one quest. With <paramref name="mapIds"/>, only what's needed on that map (plus fail rules that
    /// apply everywhere). <paramref name="done"/> gives objective progress so finished objectives are left out.
    /// </summary>
    public static QuestSetup For(GameDataSnapshot d, TaskInfo task, IReadOnlyDictionary<string, int>? done = null, IReadOnlySet<string>? mapIds = null, QuestNote? note = null)
    {
        note ??= QuestNotes.For(task.Id);
        bool NoteOnMap(NoteItem n) => mapIds == null || n.Map == null || mapIds.Any(m => string.Equals(d.MapName(m), n.Map, StringComparison.OrdinalIgnoreCase));
        bool OnMap(TaskObjective o)
        {
            if (mapIds == null) return true;
            var maps = o.MapIds.Concat(o.Zones.Select(z => z.MapId)).Where(m => m.Length > 0).ToArray();
            return maps.Length == 0 || maps.Any(mapIds.Contains);
        }
        var open = task.Objectives
            .Where(o => !task.IsHidden(o.Id))
            .Where(o => done == null || done.GetValueOrDefault(o.Id) < o.Count)
            .ToArray();
        var here = open.Where(OnMap).ToArray();

        var bring = new List<GuideItem>();
        var reasons = new Dictionary<string, List<string>>();
        void Add(string id, int count, string why)
        {
            // One line per item: an item several objectives need adds up. Its reason is the first objective's,
            // with "+N more" for the rest (three "stash the Nth pack" lines say nothing the count doesn't).
            var have = bring.FindIndex(b => b.Id == id);
            var list = reasons.TryGetValue(id, out var l) ? l : reasons[id] = [];
            if (!list.Contains(why)) list.Add(why);
            var text = list.Count > 1 ? $"{list[0]} (+{list.Count - 1} more)" : why;
            if (have >= 0) bring[have] = bring[have] with { Count = bring[have].Count + count, For = text };
            else bring.Add(Icon(new GuideItem(id, d.ItemName(id), count, text)));
        }
        foreach (var o in here)
        {
            var why = Short(o.Description);
            switch (o.Type)
            {
                case "mark":
                    Add(o.Needs?.MarkerItem ?? o.ItemIds.FirstOrDefault() ?? "", 1, why);
                    break;
                case "plantItem":
                    // Several ids are alternatives ("any of these"): list the first; the card shows the rest.
                    if (o.ItemIds.Length > 0) Add(o.ItemIds[0], o.Count, o.ItemIds.Length > 1 ? $"{why} (or another of {o.ItemIds.Length})" : why);
                    break;
                case "useItem":
                    if (o.ItemIds.Length > 0) Add(o.ItemIds[0], o.Count, o.ItemIds.Length > 1 ? $"{why} (or another of {o.ItemIds.Length})" : why);
                    break;
            }
        }
        bring.RemoveAll(b => b.Id.Length == 0);
        // A hand-checked list replaces the worked-out one (it can say "any of these" and get counts right).
        if (note?.Bring is { Length: > 0 } noteBring)
        {
            bring.Clear();
            if (here.Length > 0)
                foreach (var n in noteBring.Where(NoteOnMap))
                    if (QuestNotes.ItemId(d, n.Item) is { } id)
                        bring.Add(Icon(new GuideItem(id, n.Label ?? d.ItemName(id), Math.Max(1, n.Count), n.Why ?? "")));
        }

        // Keys: an objective's key groups say which keys are alternatives ("any one of these"). The quest's own list
        // (tarkov.dev's neededKeys) is every key for a map in one list, so its keys are each needed, not either-or.
        var keys = new List<GuideItem>();
        foreach (var o in here)
        {
            foreach (var group in o.Needs?.Keys ?? [])
                foreach (var id in group.Take(4))
                    if (keys.All(x => x.Id != id)) keys.Add(Icon(new GuideItem(id, d.ItemName(id), 1, Short(o.Description) + (group.Length > 1 ? " (any one)" : ""))));
        }
        foreach (var k in task.Keys ?? [])
        {
            if (mapIds != null && !mapIds.Contains(k.MapId)) continue;
            foreach (var id in k.KeyIds.Take(8))
                if (keys.All(x => x.Id != id)) keys.Add(Icon(new GuideItem(id, d.ItemName(id), 1, d.MapName(k.MapId))));
        }
        if (here.Length > 0)
            foreach (var n in (note?.Keys ?? []).Where(NoteOnMap))
                if (QuestNotes.ItemId(d, n.Item) is { } id && keys.All(x => x.Id != id))
                    keys.Add(Icon(new GuideItem(id, n.Label ?? d.ItemName(id), 1, n.Why ?? n.Map ?? "")));

        var wear = new List<GuideLine>();
        var weapon = new List<GuideLine>();
        var conditions = new List<GuideLine>();
        foreach (var o in here)
        {
            if (o.Needs is not { } n || ReferenceEquals(n, ObjectiveNeeds.None)) continue;
            if (n.Wearing.Length > 0) wear.Add(Line(WearText(d, n.Wearing), o));
            if (n.NotWearing.Length > 0)
                wear.Add(Line("Don't wear " + Join(n.NotWearing.Take(4).Select(d.ItemName), "or") + More(n.NotWearing.Length, 4), o));
            if (n.Weapons.Length > 0)
                weapon.Add(Line((n.Weapons.Length == 1 ? "Use " : "Use one of: ") + string.Join(", ", n.Weapons.Take(5).Select(d.ItemName)) + More(n.Weapons.Length, 5), o));
            if (n.WeaponMods.Length > 0)
                weapon.Add(Line("With " + string.Join("; or ", n.WeaponMods.Take(3).Select(set => Join(set.Select(d.ItemName), "+"))) + More(n.WeaponMods.Length, 3), o));
            var bits = new List<string>();
            // Who to kill, unless the objective already says it ("Eliminate PMC operatives...": PMCs adds nothing).
            var who = n.Targets.Where(t => t != "Any").Select(TargetName).Where(w => w.Length > 0).Distinct().ToArray();
            if (who.Length > 0 && !who.All(w => o.Description.Contains(w.TrimEnd('s'), StringComparison.OrdinalIgnoreCase)))
                bits.Add(Targets(n.Targets.Where(t => t != "Any")));
            if (n.BodyParts.Length is > 0 and < 7) bits.Add("hits to the " + Join(n.BodyParts.Select(BodyPart).Distinct(), "or"));
            if (n.Distance is { } dist) bits.Add(Distance(dist));
            if (n.FromHour is { } from && n.UntilHour is { } until) bits.Add($"between {from:00}:00 and {until:00}:00 in-game time");
            if (n.HealthEffects.Length > 0) bits.Add(string.Join(", ", n.HealthEffects.Select(Health)));
            if (n.ExitStatus.Length > 0 && o.Type == "extract" && Exit(n.ExitStatus) is { Length: > 0 } exit) bits.Add(exit);
            if (note?.ConditionsOff?.Contains(o.Id) == true) bits.Clear();
            if (bits.Count > 0) conditions.Add(Line($"{Short(o.Description)}: {string.Join(", ", bits)}", o));
        }

        var handIn = open
            .Where(o => o.Type is "giveItem" && o.ItemIds.Length > 0 && !o.ItemIds.All(IsMoney))
            .Select(o => Icon(new GuideItem(o.ItemIds[0], d.ItemName(o.ItemIds[0]) + (o.ItemIds.Length > 1 ? $" (or another of {o.ItemIds.Length})" : ""), o.Count, "hand in", o.FoundInRaid)))
            .ToArray();

        var fails = (task.FailRules ?? [])
            .Where(f => mapIds == null || f.MapIds.Length == 0 || f.MapIds.Any(mapIds.Contains) || f.Zones.Any(z => mapIds.Contains(z.MapId)))
            .Select(f => FailText(d, f))
            .Where(t => t != null)
            .Select(t => new GuideLine(t!, task.Id, task.Name))
            // Quests that rule each other out: starting or finishing the other one fails this one.
            .Concat(task.FailsWhen
                .Where(f => d.Tasks.ContainsKey(f.TaskId))
                .Select(f => new GuideLine(OtherQuestFail(d.Tasks[f.TaskId].Name, f.Statuses), task.Id, task.Name, Kind: "quest")))
            .ToArray();

        var maps = open.SelectMany(o => o.MapIds.Concat(o.Zones.Select(z => z.MapId))).Where(m => m.Length > 0)
            .Select(d.MapName).Distinct().ToArray();

        GuideLine Line(string text, TaskObjective o) => new(text, task.Id, task.Name, o.Id);
        GuideItem Icon(GuideItem g) => d.Items.TryGetValue(g.Id, out var it) ? g with { Icon = it.IconLink, Bg = it.BackgroundColor } : g;
        return new QuestSetup([.. bring], [.. keys], [.. wear], [.. weapon], [.. conditions], handIn, fails, maps);
    }

    /// <summary>
    /// What to wear. tarkov.dev lists gear as sets without saying whether you need all of them or any one ("wear
    /// a beanie and sunglasses" and "wear any of these headsets" look the same). You can wear one thing per gear
    /// slot, so sets for different slots are all needed and sets for the same slot are alternatives.
    /// </summary>
    public static string WearText(GameDataSnapshot d, string[][] sets)
    {
        string Slot(string[] set)
        {
            var types = set.Length > 0 && d.Items.TryGetValue(set[0], out var i) ? i.Types : [];
            foreach (var s in new[] { "helmet", "headphones", "glasses", "armor", "rig", "backpack" })
                if (types.Contains(s)) return s;
            return set.Length > 0 ? d.ItemName(set[0]).Contains("mask", StringComparison.OrdinalIgnoreCase) ? "mask" : "other" : "";
        }
        var bySlot = sets.Where(s => s.Length > 0).GroupBy(Slot).ToList();
        var parts = bySlot.Select(g =>
        {
            var options = g.Select(set => Join(set.Select(d.ItemName), "+")).ToList();
            return options.Count == 1 ? options[0]
                : (bySlot.Count == 1 ? "one of: " : "") + Join(options.Take(5), "or") + More(options.Count, 5);
        }).ToList();
        // Gear tarkov.dev doesn't type (caps, beanies, scarves) shares the "other" slot, so it reads as alternatives.
        return "Wear " + Join(parts, "and");
    }

    private static string OtherQuestFail(string other, string[] statuses)
    {
        var s = statuses.Select(x => x.ToLowerInvariant()).ToHashSet();
        if (s.SetEquals(["failed"])) return $"Fails if \"{other}\" fails";
        if (s.Contains("active")) return $"Fails if you start or finish \"{other}\" (you can only do one of them)";
        return $"Fails if you finish \"{other}\" first (you can only do one of them)";
    }

    /// <summary>A fail condition in plain words, or null when the data doesn't say enough to describe it.</summary>
    public static string? FailText(GameDataSnapshot d, FailRule f)
    {
        var maps = f.MapIds.Concat(f.Zones.Select(z => z.MapId)).Where(m => m.Length > 0).Select(d.MapName).Distinct().ToArray();
        var where = maps.Length is > 0 and < 4 ? " on " + Join(maps, "or") : "";
        switch (f.Type)
        {
            case "extract" when f.Needs.ExitStatus.Length > 0:
                return $"Fails if you {Join(f.Needs.ExitStatus.Select(ExitWord).Where(w => w.Length > 0).Distinct(), "or")}{where}";
            case "shoot" when f.Needs.Targets.Length > 0:
                // A long list is named by kind ("any boss"); a short one by name.
                var who = f.Needs.Targets.Length > 6 ? Join(Kinds(f.Needs.Targets), "or") : Targets(f.Needs.Targets);
                return $"Fails if you kill {who}{where}";
            case "useItem":
                var items = f.ItemIds.Take(3).Select(d.ItemName).ToArray();
                return items.Length == 0 ? null : $"Fails if you use {(f.ItemIds.Length > 3 ? "any medicine (" + string.Join(", ", items) + ", ...)" : Join(items, "or"))}{where}";
            case "plantItem" or "mark" when f.Zones.Length > 0:
                var thing = f.ItemIds.Length > 0 ? d.ItemName(f.ItemIds[0]) : "the item";
                return $"Fails if you use the {thing} at the wrong place{where} (red ✕ on the map)";
            default:
                return null;
        }
    }

    private static string ExitWord(string status) => status switch
    {
        "ExpBonusKilled" or "Killed" => "die",
        "ExpBonusLeft" or "Left" => "leave the raid",
        "ExpBonusMissingInAction" or "MissingInAction" => "go MIA",
        "ExpBonusRunner" or "Runner" => "get Run Through",
        _ => "",
    };

    private static string Exit(string[] statuses)
    {
        var ok = statuses.Select(s => s switch
        {
            "ExpBonusSurvived" or "Survived" => "survive",
            "ExpBonusRunner" or "Runner" => "Run Through",
            "Transit" or "marathon" => "transit",
            _ => "",
        }).Where(s => s.Length > 0).Distinct().ToArray();
        // Only what the objective's text doesn't say: whether a Run Through or a transit counts.
        if (ok.Contains("transit")) return ok.Contains("Run Through") ? "Run Through or a transit counts too" : "a transit to another map counts too";
        return ok.Contains("Run Through") ? "Run Through counts too"
            : ok.Contains("survive") ? "needs Survived status (a Run Through doesn't count)"
            : "";
    }

    private static string Distance(string d)
    {
        var parts = d.Split(' ', 2);
        return parts[0] switch
        {
            ">=" or ">" => $"from {parts[1]} or further",
            "<=" or "<" => $"within {parts[1]}",
            _ => $"at {parts[1]}",
        };
    }

    private static string Health(string h)
    {
        var parts = h.Split(':', 2);
        var who = parts[0] == "you" ? "while you have" : "target has";
        return $"{who} {parts[1].Trim()}";
    }

    private static string BodyPart(string p) => p switch
    {
        "Head" => "head",
        "Chest" => "chest",
        "Stomach" => "stomach",
        "LeftArm" or "RightArm" => "arms",
        "LeftLeg" or "RightLeg" => "legs",
        _ => p.ToLowerInvariant(),
    };

    /// <summary>Who to kill, in the game's words: "Scavs", "PMCs", "Reshala or his guards".</summary>
    public static string Targets(IEnumerable<string> names)
    {
        var words = names.Select(TargetName).Where(n => n.Length > 0).Distinct().ToList();
        return Join(words.Take(6), "or") + (words.Count > 6 ? $" (+{words.Count - 6} more)" : "");
    }

    /// <summary>Kill targets by kind: "any boss", "any boss guard", "any Scav"... The Goons' Big Pipe and Birdeye are bosses.</summary>
    public static IEnumerable<string> Kinds(IEnumerable<string> names) => names.Select(n => n switch
    {
        "followerBigPipe" or "followerBirdEye" => "any boss",
        _ when n.Contains("BlackDiv") => "any Raider",
        _ when n.StartsWith("boss") => "any boss",
        _ when n.StartsWith("follower") || n == "tagillaHelperAgro" => "any boss guard",
        "Savage" or "assaultGroup" or "Marksman" or "cursedAssault" => "any Scav",
        _ when n.StartsWith("exUsec", StringComparison.OrdinalIgnoreCase) => "any Rogue",
        _ when n.StartsWith("pmcBot", StringComparison.OrdinalIgnoreCase) || n == "blackDivision" => "any Raider",
        "AnyPmc" or "Usec" or "Bear" => "any PMC",
        _ when n.StartsWith("sectant") => "any cultist",
        "Any" => "anyone",
        _ => TargetName(n),
    }).Distinct();

    private static string TargetName(string n) => n switch
    {
        "Any" => "anyone",
        "AnyPmc" => "PMCs",
        "Usec" => "USEC PMCs",
        "Bear" => "BEAR PMCs",
        "Savage" => "Scavs",
        "assaultGroup" => "Scavs",
        "Marksman" => "Scav snipers",
        "PmcBot" or "pmcBot" => "Raiders",
        "pmcBotBlackDiv" or "blackDivision" => "Black Division",
        "ExUsec" or "exUsec" or "exUsecFree" => "Rogues",
        "sectantPriest" => "the Cultist Priest",
        "sectantWarrior" or "sectantPredvestnik" => "cultists",
        "bossBully" => "Reshala",
        "followerBully" => "Reshala's guards",
        "bossBullyBlackDiv" or "followerBullyBlackDiv" => "Black Division",
        "bossKilla" or "bossKillaAgro" => "Killa",
        "bossKojaniy" => "Shturman",
        "followerKojaniy" => "Shturman's guards",
        "bossGluhar" => "Glukhar",
        "followerGluharScout" => "Glukhar's scouts",
        "followerGluharAssault" or "followerGluharSecurity" or "followerGluharSnipe" => "Glukhar's guards",
        "bossSanitar" => "Sanitar",
        "followerSanitar" => "Sanitar's guards",
        "bossTagilla" or "bossTagillaAgro" => "Tagilla",
        "infectedTagilla" => "infected Tagilla",
        "tagillaHelperAgro" => "Tagilla's helper",
        "bossKnight" => "Knight",
        "followerBigPipe" => "Big Pipe",
        "followerBirdEye" => "Birdeye",
        "bossZryachiy" => "Zryachiy",
        "bossBoar" => "Kaban",
        "bossBoarSniper" => "Kaban's snipers",
        "followerBoar" or "followerBoarClose1" or "followerBoarClose2" => "Kaban's guards",
        "bossKolontay" => "Kollontay",
        "followerKolontayAssault" or "followerKolontaySecurity" => "Kollontay's guards",
        "bossPartisan" => "Partisan",
        "bossStormtrooper" => "the stormtrooper boss",
        "bossWedge" or "bossWedgeLab" => "Wedge",
        "followerWedgeLab" => "Wedge's guards",
        _ => n.StartsWith("boss") ? n[4..] : n.StartsWith("follower") ? n[8..] + "'s guards" : n,
    };

    private static bool IsMoney(string id) => id is "5449016a4bdc2d6f028b456f" or "5696686a4bdc2da3298b456a" or "569668774bdc2da2298b4568";

    /// <summary>An objective's text without its map ("... on Customs"), for "what it's for" labels.</summary>
    private static string Short(string text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text, @"\s+(on|in|at) (the )?(Customs|Woods|Shoreline|Interchange|Reserve|Lighthouse|Factory|Streets of Tarkov|Ground Zero|The Lab|The Labyrinth|Icebreaker|any location)\b.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return t.Length > 70 ? t[..67].TrimEnd() + "…" : t;
    }

    private static string Join(IEnumerable<string> parts, string last)
    {
        var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return list.Count switch
        {
            0 => "",
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + $" {last} " + list[^1],
        };
    }

    private static string More(int total, int shown) => total > shown ? $" (+{total - shown} more)" : "";
}
