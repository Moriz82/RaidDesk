using System.Text;
using System.Text.RegularExpressions;
using RaidDesk.GameData;

namespace RaidDesk.Stash;

/// <summary>One item name found on a screenshot. X/Y is where the name sits on screen (top-right corner of the icon).</summary>
public sealed record StashHit(string ItemId, int Count, string Text, bool Ambiguous, double X = 0, double Y = 0, bool Fuzzy = false);

public sealed record StashMatch(Dictionary<string, int> Items, List<StashHit> Hits, List<string> Unmatched);

/// <summary>Finds an item from the short name printed on its icon ("Salewa", "M.parts", "Gas an.").</summary>
public sealed class ShortNameIndex
{
    private readonly Dictionary<string, ItemInfo[]> _byKey;
    private readonly Dictionary<int, string[]> _keysByLength;

    public ShortNameIndex(IEnumerable<ItemInfo> items)
    {
        _byKey = items
            .Where(i => i.ShortName.Length > 0 && !i.Types.Contains("preset"))
            .GroupBy(i => Canon(i.ShortName))
            .Where(g => g.Key.Length >= 2)
            .ToDictionary(g => g.Key, g => g.ToArray());
        _keysByLength = _byKey.Keys.GroupBy(k => k.Length).ToDictionary(g => g.Key, g => g.ToArray());
    }

    /// <summary>
    /// Upper case, letters and digits only; 0 and 1 count as O and I because OCR mixes them up.
    /// Tarkov's font writes zero with a slash, which OCR returns as the letter Ø.
    /// </summary>
    public static string Canon(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToUpperInvariant())
        {
            if (!char.IsLetterOrDigit(ch)) continue;
            sb.Append(ch switch { '0' or 'Ø' or 'Θ' => 'O', '1' => 'I', _ => ch });
        }
        return sb.ToString();
    }

    // Letters Windows OCR swaps on Tarkov's labels ("RGO-5" for RGD-5).
    private static readonly Dictionary<char, char[]> LookAlikes = new()
    {
        ['O'] = ['D', 'Q', 'C'], ['D'] = ['O'], ['Q'] = ['O'], ['C'] = ['O'],
        ['B'] = ['8'], ['8'] = ['B'], ['S'] = ['5'], ['5'] = ['S'], ['G'] = ['6'], ['6'] = ['G'],
        ['Z'] = ['2'], ['2'] = ['Z'], ['I'] = ['L'], ['L'] = ['I'], ['U'] = ['V'], ['V'] = ['U'],
    };

    public ItemInfo[]? Exact(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>
    /// One OCR slip allowed, and only when that points to a single name. Longer names (5+) allow any one
    /// letter wrong, missing or extra. Short names (3-4) allow only a look-alike letter ("RGO5" is RGD-5)
    /// or one stray letter at either end ("FV4O" is V40, the F being the label's edge).
    /// </summary>
    public ItemInfo[]? Fuzzy(string key)
    {
        if (key.Length is 3 or 4) return ShortFuzzy(key);
        if (key.Length < 5) return null;
        string? found = null;
        for (var len = key.Length - 1; len <= key.Length + 1; len++)
        {
            if (!_keysByLength.TryGetValue(len, out var keys)) continue;
            foreach (var k in keys)
            {
                if (!WithinOneEdit(key, k)) continue;
                if (found != null) return null; // two names this close: don't guess
                found = k;
            }
        }
        return found == null ? null : _byKey[found];
    }

    private ItemInfo[]? ShortFuzzy(string key)
    {
        var found = new HashSet<string>();
        var chars = key.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!LookAlikes.TryGetValue(chars[i], out var swaps)) continue;
            var keep = chars[i];
            foreach (var c in swaps)
            {
                chars[i] = c;
                var k = new string(chars);
                if (_byKey.ContainsKey(k)) found.Add(k);
            }
            chars[i] = keep;
        }
        if (key.Length == 4)
        {
            if (_byKey.ContainsKey(key[1..])) found.Add(key[1..]);
            if (_byKey.ContainsKey(key[..^1])) found.Add(key[..^1]);
        }
        return found.Count == 1 ? _byKey[found.First()] : null;
    }

    private static bool WithinOneEdit(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1) return false;
        int i = 0, j = 0, edits = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (a.Length > b.Length) i++;
            else if (b.Length > a.Length) j++;
            else { i++; j++; }
        }
        return edits + (a.Length - i) + (b.Length - j) <= 1;
    }
}

/// <summary>
/// Turns the words read from a stash screenshot into item counts.
/// Each item shows its short name in the top-right corner of its icon; stacks show the count bottom-right.
/// </summary>
public static partial class StashMatcher
{
    [GeneratedRegex(@"^\d{1,6}$")]
    private static partial Regex DigitsRx();

    // Stat numbers on the character screen ("12.00", "3.16/20", "233/234"), never an item name.
    [GeneratedRegex(@"\d[.,/][\dØ]")]
    private static partial Regex NumberRx();

    // Words from the game's own screens that also happen to be item short names, or close to one.
    private static readonly HashSet<string> ScreenWords =
    [
        "STASH", "SEARCH", "SORT", "TABLE", "SORTTABLE", "BACK", "NEXT", "READY", "TRADING", "HIDEOUT", "CHARACTER", "MESSENGER",
        "HANDBOOK", "OVERALL", "SKILLS", "HEALTH", "TASKS", "GEAR", "PREPARE", "INSURANCE", "WEIGHT", "FILTER",
        "ACHIEVEMENTS", "PRESTIGE", "FLEA", "MARKET", "BUILDS", "SURVEY", "EXPANSIONS", "TRADERS", "MAIN", "MENU", "QUICK", "USE",
        "MAP", "CUSTOMIZATION", "NEWPRESET", "PRESET",
        // Equipment slot headings on the character screen.
        "EARPIECE", "HEADWEAR", "FACECOVER", "ARMBAND", "BODYARMOR", "EYEWEAR", "DOGTAG", "SLING", "ONSLING", "ONBACK",
        "HOLSTER", "SHEATH", "TACTICALRIG", "BACKPACK", "POCKETS", "SECURE", "SPECIAL", "SLOTS",
    ];

    // Money stack counts are too small to read reliably (a hidden €2 610 read as 2273), and the planner
    // doesn't use money, so stacks of it are skipped.
    public static readonly HashSet<string> Money = ["5449016a4bdc2d6f028b456f", "5696686a4bdc2da3298b456a", "569668774bdc2da2298b4568"];

    // Items that open in a window. The window's title repeats the item's name, in bigger letters than icon labels.
    private static readonly string[] Openable = ["container", "backpack", "rig"];

    /// <summary>
    /// Stash and trader screens have the stash's "Sort table" button. Skills, statistics and other
    /// screens don't, and their text would otherwise be read as item names.
    /// </summary>
    public static bool IsStashScreen(IEnumerable<OcrPage> passes) =>
        passes.Any(p => p.Lines.Any(l =>
        {
            var keys = l.Words.Select(w => ShortNameIndex.Canon(w.Text)).ToList();
            var sort = keys.FindIndex(k => k.EndsWith("SORT"));
            return keys.Contains("SORTTABLE") || (sort >= 0 && sort + 1 < keys.Count && keys[sort + 1] == "TABLE");
        }));

    public static StashMatch Match(OcrPage page, ShortNameIndex index, IReadOnlySet<string> preferred)
    {
        var cell = CellSize(page.Height);
        // The tab bar along the top, and the quick-use slots and menu bar along the bottom, aren't stash.
        var top = cell * 0.6;
        var bottom = page.Height - cell * 0.95;
        var lines = page.Lines
            .Select(l => l.Words.Where(w => w.Y >= top && w.Y <= bottom).OrderBy(w => w.X).ToArray())
            .Where(ws => ws.Length > 0)
            .ToArray();
        var digits = lines.SelectMany(l => l).Where(w => DigitsRx().IsMatch(w.Text)).ToList();
        var items = new Dictionary<string, int>();
        var hits = new List<StashHit>();
        var unmatched = new List<string>();

        foreach (var words in lines)
        {
            var i = 0;
            while (i < words.Length)
            {
                var matched = false;
                for (var len = Math.Min(3, words.Length - i); len >= 1 && !matched; len--)
                {
                    var window = words.AsSpan(i, len).ToArray();
                    if (!Tight(window)) continue;
                    var text = string.Join(" ", window.Select(w => w.Text));
                    var key = ShortNameIndex.Canon(text);
                    if (key.Length < 2 || DigitsRx().IsMatch(text) || NumberRx().IsMatch(text)) continue;
                    // A tab or slot heading, maybe with its icon read as a letter in front ("O HIDEOUT").
                    if (ScreenWords.Contains(key) || (key.Length >= 4 && ScreenWords.Contains(key[1..]))) continue;

                    var exact = index.Exact(key);
                    var candidates = exact ?? index.Fuzzy(key);
                    if (candidates == null) continue;

                    var item = Pick(candidates, preferred);
                    i += len;
                    matched = true;
                    if (Money.Contains(item.Id) || IsWindowTitle(window, text, item, cell)) continue;

                    var count = item.StackMax > 1 ? StackCount(window, digits, cell) ?? 1 : 1;
                    items[item.Id] = items.GetValueOrDefault(item.Id) + count;
                    hits.Add(new StashHit(item.Id, count, text, candidates.Length > 1, window[^1].Right, window.Min(w => w.Y), exact == null));
                }
                if (!matched)
                {
                    if (words[i].Text.Count(char.IsLetter) >= 3) unmatched.Add(words[i].Text);
                    i++;
                }
            }
        }
        return new StashMatch(items, hits, unmatched);
    }

    /// <summary>
    /// The same screenshot read at several zoom levels. Each label is taken from whichever readings found it:
    /// readings of one spot are grouped by position, the item most of them agree on wins (exact reads beat
    /// guessed ones), and its stack count is the largest any reading saw.
    /// </summary>
    public static StashMatch MatchPasses(IReadOnlyList<OcrPage> passes, ShortNameIndex index, IReadOnlySet<string> preferred)
    {
        if (passes.Count == 1) return Match(passes[0], index, preferred);
        var cell = CellSize(passes[0].Height);
        var tol = cell * 0.3;
        var spots = new List<List<(StashHit Hit, int Pass)>>();
        var unmatched = new List<string>();
        for (var p = 0; p < passes.Count; p++)
        {
            var m = Match(passes[p], index, preferred);
            if (p == 0) unmatched = m.Unmatched;
            foreach (var h in m.Hits)
            {
                var spot = spots.FirstOrDefault(s => s.All(x => x.Pass != p)
                    && Math.Abs(s[0].Hit.X - h.X) <= tol && Math.Abs(s[0].Hit.Y - h.Y) <= tol);
                if (spot == null) spots.Add(spot = []);
                spot.Add((h, p));
            }
        }

        var hits = new List<StashHit>();
        foreach (var spot in spots)
        {
            var best = spot.GroupBy(x => x.Hit.ItemId)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Count(x => !x.Hit.Fuzzy))
                .ThenBy(g => g.Min(x => x.Pass))
                .First();
            var first = best.OrderBy(x => x.Hit.Fuzzy).ThenBy(x => x.Pass).First().Hit;
            hits.Add(first with { Count = best.Max(x => x.Hit.Count) });
        }
        var items = hits.GroupBy(h => h.ItemId).ToDictionary(g => g.Key, g => g.Sum(h => h.Count));
        return new StashMatch(items, hits, unmatched);
    }

    /// <summary>
    /// Strips worth a second, closer look. A row of identical short labels ("F-1 F-1 F-1") sometimes comes
    /// back as one junk word ("uuuuuua") far wider and taller than its letters could be; read alone and
    /// enlarged, the same strip reads cleanly. Each strip covers the label line at the junk word's top.
    /// </summary>
    public static List<OcrRect> JunkStrips(IReadOnlyList<OcrPage> passes, int max = 10)
    {
        if (passes.Count == 0) return [];
        var width = passes[0].Width;
        var height = passes[0].Height;
        var cell = CellSize(height);
        var strips = new List<OcrRect>();
        foreach (var w in passes.SelectMany(p => p.Lines).SelectMany(l => l.Words))
        {
            var junk = w.H > cell * 0.45 || w.W > Math.Max(3, w.Text.Length) * cell * 0.3;
            if (!junk || w.Y < cell * 0.6 || w.Y > height - cell * 0.95) continue;
            var x = Math.Max(0, w.X - cell * 0.8);
            var y = Math.Max(0, w.Y - cell * 0.12);
            var r = new OcrRect(x, y, Math.Min(width, w.Right + cell * 0.8) - x, Math.Min(cell * 0.42, height - y));
            // Join strips on the same label line that touch.
            var same = strips.FindIndex(s => Math.Abs(s.Y - r.Y) < cell * 0.25 && s.X <= r.Right && r.X <= s.Right);
            if (same < 0) strips.Add(r);
            else
            {
                var s = strips[same];
                var left = Math.Min(s.X, r.X);
                strips[same] = new OcrRect(left, Math.Min(s.Y, r.Y), Math.Max(s.Right, r.Right) - left, s.H);
            }
        }
        return strips.OrderByDescending(s => s.W).Take(max).ToList();
    }

    /// <summary>Size of one stash square in pixels for a screenshot of this height.</summary>
    public static double CellSize(int screenHeight) => 63.0 * Math.Max(screenHeight, 1) / 1080.0;

    /// <summary>
    /// Drops items an earlier screenshot of the same scan already counted. Two cases are recognised:
    /// the stash was scrolled (everything moved up or down by the same amount), and windows that stayed
    /// open (an opened case or backpack sits at the same spot on both screenshots).
    /// </summary>
    public static List<StashHit> NewOnly(IEnumerable<IReadOnlyList<StashHit>> earlierPages, IReadOnlyList<StashHit> current, double cell)
    {
        var tol = cell * 0.2;
        var remaining = current.ToList();
        foreach (var earlier in earlierPages)
        {
            if (earlier.Count == 0 || remaining.Count == 0) continue;

            // How far did things move? Every same-item pair in the same column votes for its vertical shift.
            var votes = new List<double>();
            foreach (var c in remaining)
                foreach (var e in earlier)
                    if (e.ItemId == c.ItemId && Math.Abs(e.X - c.X) <= tol) votes.Add(e.Y - c.Y);
            var shifts = new List<double>();
            var best = Cluster(votes.Where(v => Math.Abs(v) > tol), tol);
            if (best is { Support: >= 2 }) shifts.Add(best.Value.Center);
            if (votes.Count(v => Math.Abs(v) <= tol) >= 2) shifts.Add(0);
            if (shifts.Count == 0) continue;

            var used = new bool[earlier.Count];
            remaining = remaining.Where(c =>
            {
                for (var k = 0; k < earlier.Count; k++)
                {
                    var e = earlier[k];
                    if (used[k] || e.ItemId != c.ItemId || Math.Abs(e.X - c.X) > tol) continue;
                    if (shifts.Any(s => Math.Abs(e.Y - c.Y - s) <= tol)) { used[k] = true; return false; }
                }
                return true;
            }).ToList();
        }
        return remaining;
    }

    /// <summary>What a later screenshot changed: items it shows that weren't there, and items that left the spots it shows.</summary>
    public sealed record Supersession(List<StashHit> Added, List<StashHit> Gone, List<(StashHit Now, StashHit Before)> Kept);

    /// <summary>
    /// A screenshot taken after the scan (say, after a raid) against what earlier screenshots showed.
    /// <paramref name="earlierNewestFirst"/> holds, per earlier screenshot, the item spots it still speaks for;
    /// spots this screenshot shows are taken out of those lists, so the newest view of each spot wins.
    /// An item counts as gone only when its spot is clearly on screen and the rest of that area lines up
    /// (at least 3 items matched, and most of the area's items still there), so a misread doesn't delete things.
    /// </summary>
    public static Supersession Supersede(IReadOnlyList<List<StashHit>> earlierNewestFirst, IReadOnlyList<StashHit> current, double cell, double height)
    {
        var tol = cell * 0.2;
        var top = cell * 0.9;
        var bottom = height - cell * 1.25;
        var open = current.ToList();
        var kept = new List<(StashHit, StashHit)>();
        var gone = new List<StashHit>();

        foreach (var earlier in earlierNewestFirst)
        {
            if (earlier.Count == 0 || open.Count == 0) continue;

            var votes = new List<double>();
            foreach (var c in open)
                foreach (var e in earlier)
                    if (e.ItemId == c.ItemId && Math.Abs(e.X - c.X) <= tol) votes.Add(e.Y - c.Y);
            var shifts = new List<double>();
            if (votes.Count(v => Math.Abs(v) <= tol) >= 2) shifts.Add(0);
            var best = Cluster(votes.Where(v => Math.Abs(v) > tol), tol);
            if (best is { Support: >= 2 }) shifts.Add(best.Value.Center);
            if (shifts.Count == 0) continue;

            var used = new bool[earlier.Count];
            var pairs = shifts.ToDictionary(s => s, _ => new List<(StashHit Now, StashHit Before)>());
            foreach (var c in open.ToList())
            {
                for (var k = 0; k < earlier.Count; k++)
                {
                    var e = earlier[k];
                    if (used[k] || e.ItemId != c.ItemId || Math.Abs(e.X - c.X) > tol) continue;
                    var s = shifts.FirstOrDefault(sh => Math.Abs(e.Y - c.Y - sh) <= tol, double.NaN);
                    if (double.IsNaN(s)) continue;
                    used[k] = true;
                    pairs[s].Add((c, e));
                    open.Remove(c);
                    break;
                }
            }

            var leaving = new HashSet<int>();
            foreach (var (s, list) in pairs)
            {
                if (list.Count == 0) continue;
                var minX = list.Min(p => p.Now.X) - 1.5 * cell;
                var maxX = list.Max(p => p.Now.X) + 1.5 * cell;
                var missing = Enumerable.Range(0, earlier.Count)
                    .Where(k => !used[k] && earlier[k].X >= minX && earlier[k].X <= maxX && earlier[k].Y - s >= top && earlier[k].Y - s <= bottom)
                    .ToList();
                if (list.Count >= 3 && list.Count >= 0.6 * (list.Count + missing.Count)) leaving.UnionWith(missing);
                kept.AddRange(list);
            }
            gone.AddRange(leaving.Select(k => earlier[k]));
            for (var k = earlier.Count - 1; k >= 0; k--)
            {
                if (used[k] || leaving.Contains(k)) earlier.RemoveAt(k);
            }
        }
        return new Supersession(open, gone, kept);
    }

    private static (double Center, int Support)? Cluster(IEnumerable<double> values, double tol)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        (double, int)? best = null;
        for (int i = 0, j = 0; i < sorted.Length; i++)
        {
            while (sorted[i] - sorted[j] > 2 * tol) j++;
            var n = i - j + 1;
            if (best == null || n > best.Value.Item2) best = ((sorted[i] + sorted[j]) / 2, n);
        }
        return best;
    }

    // Words of one name sit close together; a wide gap means the next item's name.
    private static bool Tight(OcrWord[] window)
    {
        for (var k = 1; k < window.Length; k++)
        {
            var gap = window[k].X - window[k - 1].Right;
            if (gap > 0.8 * Math.Max(window[k].H, window[k - 1].H)) return false;
        }
        return true;
    }

    // At 1440p icon labels are about 11 px tall (14 with g, j, p, q or y); a window title is about 14.5 (18).
    // Only items that open in a window can have one, so a tall reading of any other name is still counted.
    private static bool IsWindowTitle(OcrWord[] window, string text, ItemInfo item, double cell)
    {
        if (!item.Types.Any(t => Openable.Contains(t))) return false;
        var tall = text.Any(c => c is 'g' or 'j' or 'p' or 'q' or 'y') ? 0.195 : 0.16;
        return window.Max(w => w.H) >= cell * tall;
    }

    private static ItemInfo Pick(ItemInfo[] candidates, IReadOnlySet<string> preferred) =>
        candidates.FirstOrDefault(c => preferred.Contains(c.Id))
        ?? candidates.OrderBy(c => c.Types.Contains("gun") ? 1 : 0).ThenByDescending(c => c.Avg24hPrice ?? 0).First();

    // A stack's count is printed at the bottom-right of the same square as its name.
    private static int? StackCount(OcrWord[] name, List<OcrWord> digits, double cell)
    {
        var top = name.Min(w => w.Y);
        var bottom = name.Max(w => w.Bottom);
        var right = name.Max(w => w.Right);
        var best = digits
            .Where(d => d.Y >= bottom - 2 && d.Bottom <= top + cell * 1.15 && d.Right >= right - cell * 0.6 && d.Right <= right + cell * 0.25)
            .OrderBy(d => Math.Abs(d.Right - right) + (d.Y - bottom))
            .FirstOrDefault();
        return best != null && int.TryParse(best.Text, out var n) && n > 0 ? n : null;
    }
}
