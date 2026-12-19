using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Planning;

/// <summary>
/// One reason to keep an item. Kind is quest, hideout, story, wishlist or keep.
/// Now means it's needed for something you can do now: a quest that's running or can be started, the next Hideout
/// level, a story step. Otherwise it's needed later (a locked quest, a Hideout level after the next).
/// </summary>
public sealed record ItemNeed(string Kind, string For, int Count, bool FoundInRaid, bool Now, string? TaskId = null, int AnyOf = 1);

/// <summary>
/// Everything you'd want to know about an item at a glance: what it's worth, where to sell it, whether anything needs it,
/// how many you have, and a one-line verdict.
/// </summary>
public sealed record ItemReport(
    string Id, string Name, string ShortName, string Icon, string Bg, int Width, int Height,
    long? Flea, long? FleaLow, bool FleaBanned, string? Trader, long TraderPrice, long PerSlot, long Value,
    int Have, int NeedNow, int NeedLater, ItemNeed[] Needs, string Verdict, string VerdictKind);

public static class ItemReports
{
    private const string Roubles = "5449016a4bdc2d6f028b456f";
    private const string Dollars = "5696686a4bdc2da3298b456a";
    private const string Euros = "569668774bdc2da2298b4568";

    /// <summary>
    /// Every item something needs, with what for: quests you haven't finished (hand-ins, and items to plant or mark
    /// with), Hideout levels you haven't built, story steps, your wishlist and your locked items.
    /// </summary>
    public static Dictionary<string, List<ItemNeed>> Needs(GameDataSnapshot d, ModeProgress p, IReadOnlyList<ExtraNeed>? story = null)
    {
        var all = new Dictionary<string, List<ItemNeed>>();
        void Add(string id, ItemNeed n)
        {
            if (id is Roubles or Dollars or Euros || id.Length == 0) return;
            if (!all.TryGetValue(id, out var list)) all[id] = list = [];
            list.Add(n);
        }

        foreach (var t in Planner.Tasks(d, p))
        {
            if (t.Status is "completed" or "failed" || !d.Tasks.TryGetValue(t.Id, out var task)) continue;
            var now = t.Status is "active" or "available";
            foreach (var o in task.Objectives)
            {
                if (task.IsHidden(o.Id)) continue;
                var left = o.Count - Math.Min(o.Count, p.Objectives.GetValueOrDefault(o.Id));
                if (left <= 0) continue;
                switch (o.Type)
                {
                    case "giveItem" when o.ItemIds.Length > 0:
                        // "Hand over any N of these": each of them counts, so each gets the need (marked "any of").
                        foreach (var id in o.ItemIds.Take(40)) Add(id, new ItemNeed("quest", t.Name, left, o.FoundInRaid, now, t.Id, o.ItemIds.Length));
                        break;
                    case "plantItem" when o.ItemIds.Length > 0:
                        foreach (var id in o.ItemIds.Take(40)) Add(id, new ItemNeed("quest", $"{t.Name} (to plant)", left, false, now, t.Id, o.ItemIds.Length));
                        break;
                    case "mark":
                        if (o.Needs?.MarkerItem is { } marker) Add(marker, new ItemNeed("quest", $"{t.Name} (to mark)", 1, false, now, t.Id));
                        break;
                }
            }
        }

        foreach (var s in d.Stations.Values)
        {
            var built = p.Hideout.GetValueOrDefault(s.Id);
            foreach (var level in s.Levels.Where(l => l.Level > built))
                foreach (var r in level.Items)
                    Add(r.ItemId, new ItemNeed("hideout", $"{s.Name} level {level.Level}", r.Count, r.FoundInRaid, level.Level == built + 1));
        }

        foreach (var x in story ?? []) Add(x.ItemId, new ItemNeed("story", x.For, x.Count, x.FoundInRaid, true));
        foreach (var (id, n) in p.Wishlist) Add(id, new ItemNeed("wishlist", "Wishlist", n, false, true));
        foreach (var (id, n) in p.Keep) Add(id, new ItemNeed("keep", "Locked", n, false, true));
        return all;
    }

    public static ItemReport? For(GameDataSnapshot d, string itemId, IReadOnlyDictionary<string, List<ItemNeed>> needs, IReadOnlyDictionary<string, int> stash)
    {
        if (!d.Items.TryGetValue(itemId, out var item)) return null;
        var list = (needs.GetValueOrDefault(itemId) ?? [])
            .OrderByDescending(n => n.Now).ThenBy(n => n.Kind == "keep" ? 1 : 0).ThenByDescending(n => n.Count).ToArray();
        // Counts that add up: "any of" hand-ins are listed but only add up when this is the only item they take.
        int Sum(bool now) => list.Where(n => n.Now == now && n.Kind is not ("keep" or "wishlist") && n.AnyOf == 1).Sum(n => n.Count);
        var needNow = Sum(true);
        var needLater = Sum(false);

        var flea = item.NoFlea ? null : item.Avg24hPrice ?? item.LastLowPrice;
        var trader = item.BestTraderId == null ? null : d.TraderName(item.BestTraderId);
        var slots = Math.Max(1, item.Width * item.Height);
        // Selling on the flea costs a fee and takes time: only worth it clearly above the trader price.
        var fleaBetter = flea is { } f && f > item.BestTraderPrice * 1.2;
        var value = fleaBetter ? flea!.Value : item.BestTraderPrice;
        var have = stash.GetValueOrDefault(itemId);

        string verdict, kind;
        var first = list.FirstOrDefault(n => n.Kind is not "keep");
        if (list.Any(n => n.Kind == "keep"))
            (verdict, kind) = ("Keep: you locked it", "keep");
        else if (first is { Now: true })
            (verdict, kind) = ($"Keep: {first.For}{(first.FoundInRaid ? " (found in raid)" : "")}{More(list, first)}", "keep");
        else if (first != null)
            (verdict, kind) = ($"Keep for later: {first.For}{More(list, first)}", "later");
        else if (value <= 0)
            (verdict, kind) = ("Can't be sold", "none");
        else
            (verdict, kind) = (fleaBetter ? $"Sell on the flea, about {Money(flea!.Value)}" : $"Sell to {trader ?? "a trader"}, {Money(item.BestTraderPrice)}", "sell");

        // Already holding more than everything needs (counted hand-ins only; "any of" ones can't be totalled).
        var total = needNow + needLater;
        if (kind is "keep" or "later" && total > 0 && have > total
            && list.All(n => n.Kind is not ("keep" or "wishlist") && n.AnyOf == 1))
            (verdict, kind) = ($"Spare: you have {have}, everything needs {total}. Extras sell for {Money(value)}", "spare");

        return new ItemReport(item.Id, item.Name, item.ShortName, item.IconLink, item.BackgroundColor, item.Width, item.Height,
            flea, item.NoFlea ? null : item.LastLowPrice, item.NoFlea, trader, item.BestTraderPrice, value / slots, value,
            have, needNow, needLater, list, verdict, kind);
    }

    private static string More(ItemNeed[] list, ItemNeed first)
    {
        var rest = list.Count(n => n != first && n.Kind != "keep");
        return rest > 0 ? $" (+{rest} more)" : "";
    }

    public static string Money(long v) => v >= 1_000_000 ? $"{v / 1_000_000.0:0.#}M ₽" : v >= 10_000 ? $"{v / 1000}k ₽" : $"{v:N0} ₽";
}
