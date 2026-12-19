using RaidDesk.GameData;

namespace RaidDesk.Stash;

/// <summary>Which item the mouse was on, and how it was told: "name" (the full name, e.g. the hover tooltip),
/// "label" (its short-name label, with the item's size putting the mouse inside it) or "near" (the nearest label).</summary>
public sealed record LocatedItem(ItemInfo Item, string How, string Text);

/// <summary>
/// Finds the item under the mouse in a picture of the screen around it. Every item in a Tarkov grid has its short
/// name at its top-right corner, and tarkov.dev knows each item's size in squares, so a label whose item (drawn
/// from that corner, either way round) covers the mouse is the one. A full item name next to the mouse (the
/// tooltip the game shows on hover) is surer still.
/// </summary>
public static class ItemLocator
{
    /// <param name="page">The words read from the picture, in screen pixels, with the screen's height (for the square size).</param>
    public static LocatedItem? Find(OcrPage page, double mouseX, double mouseY, ShortNameIndex shortNames, FullNameIndex fullNames)
    {
        var cell = StashMatcher.CellSize(page.Height);

        // 1. A full item name next to the mouse: the tooltip the game shows on hover. It's a line of its own, so
        // the name has to be the whole line (two labels side by side can read like a name).
        LocatedItem? named = null;
        var namedDist = double.MaxValue;
        foreach (var line in page.Lines)
        {
            var words = line.Words;
            if (words.Length is < 2 or > 8) continue;
            var text = string.Join(" ", words.Select(w => w.Text));
            if (fullNames.Find(text) is not { } item) continue;
            var x0 = words.Min(w => w.X);
            var x1 = words.Max(w => w.X + w.W);
            var y = words.Min(w => w.Y);
            if (mouseX < x0 - cell * 1.5 || mouseX > x1 + cell * 1.5 || Math.Abs(mouseY - y) > cell * 1.5) continue;
            var dist = Math.Max(0, Math.Max(x0 - mouseX, mouseX - x1)) + Math.Abs(mouseY - y);
            if (dist < namedDist) (named, namedDist) = (new LocatedItem(item, "name", text), dist);
        }
        if (named != null) return named;

        // 2. A short-name label whose item covers the mouse. Items don't overlap, so when two could, the one whose
        // label is nearer the mouse wins (a big item turned the wrong way reaches over its neighbour); for one
        // label that fits several items, the smallest.
        var hits = StashMatcher.Match(page, shortNames, new HashSet<string>()).Hits;
        LocatedItem? best = null;
        var bestArea = double.MaxValue;
        var bestDist = double.MaxValue;
        var pad = cell * 0.15;
        var labelSpots = page.Lines.SelectMany(l => l.Words)
            .Where(w => w.Text.Count(char.IsLetterOrDigit) >= 2 && w.H < cell * 0.4)
            .Select(w => (X: w.X + w.W, w.Y, w.Text)).ToArray();
        foreach (var h in hits)
        {
            var key = ShortNameIndex.Canon(h.Text);
            var candidates = shortNames.Exact(key) ?? shortNames.Fuzzy(key) ?? [];
            foreach (var item in candidates)
                foreach (var (w, ht, turned) in new[] { (item.Width, item.Height, false), (item.Height, item.Width, true) })
                {
                    var right = h.X + pad;
                    var top = h.Y - pad;
                    var left = right - Math.Max(1, w) * cell - pad;
                    var bottom = top + Math.Max(1, ht) * cell + pad;
                    if (mouseX < left || mouseX > right || mouseY < top || mouseY > bottom) continue;
                    // Items don't overlap, so an item drawn over another item's label is the wrong item (or the
                    // wrong way round).
                    if (hits.Any(o => o != h && Inside(o.X - cell * 0.2, o.Y + cell * 0.2, left + pad, top + pad, right - pad, bottom - pad))) continue;
                    // The same for any word sitting where a label goes (a square's top-right corner): an item whose
                    // name didn't read is still an item.
                    if (labelSpots.Any(s => !PartOf(s, h, cell)
                        && Inside(s.X, s.Y, left + pad, top + pad, right, bottom - pad) && OnCorner(right - s.X, s.Y - top, cell))) continue;
                    var area = Math.Max(1, w) * Math.Max(1, ht);
                    // Most items lie the way they come; a turned one has to be clearly nearer to win.
                    var dist = Math.Abs(h.X - mouseX) + Math.Abs(h.Y - mouseY) + (turned && w != ht ? cell * 0.5 : 0);
                    var nearer = dist < bestDist - cell * 0.1;
                    var same = Math.Abs(dist - bestDist) <= cell * 0.1;
                    if (nearer || (same && area < bestArea)) (best, bestArea, bestDist) = (new LocatedItem(item, "label", h.Text), area, Math.Min(dist, bestDist));
                }
        }
        if (best != null) return best;

        // 3. The nearest label up and to the right of the mouse, within about a square.
        var near = hits
            .Where(h => h.X >= mouseX - cell * 0.3 && h.Y <= mouseY + cell * 0.3)
            .Select(h => (h, d: Math.Abs(h.X - mouseX) + Math.Abs(mouseY - h.Y)))
            .Where(x => x.d <= cell * 1.3)
            .OrderBy(x => x.d)
            .FirstOrDefault();
        return near.h is { } n && shortNames.Exact(ShortNameIndex.Canon(n.Text)) is { Length: > 0 } c
            ? new LocatedItem(c[0], "near", n.Text) : null;
    }

    /// <summary>Whether a word is one of the words of this label (a label can be a few words long).</summary>
    private static bool PartOf((double X, double Y, string Text) w, StashHit h, double cell) =>
        Math.Abs(w.Y - h.Y) < cell * 0.25 && w.X <= h.X + 2 && w.X >= h.X - h.Text.Length * cell * 0.15
        && h.Text.Contains(w.Text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a point lies at a square's top-right corner, the label spot, counting from the item's top-right.</summary>
    private static bool OnCorner(double fromRight, double fromTop, double cell)
    {
        var dx = ((fromRight % cell) + cell) % cell;
        var dy = ((fromTop % cell) + cell) % cell;
        return (dx < cell * 0.35 || dx > cell * 0.92) && (dy < cell * 0.35 || dy > cell * 0.92);
    }

    private static bool Inside(double x, double y, double left, double top, double right, double bottom) =>
        x > left && x < right && y > top && y < bottom;
}

/// <summary>Items by their full name, compared the way OCR reads them (see <see cref="ShortNameIndex.Canon"/>).</summary>
public sealed class FullNameIndex
{
    private readonly Dictionary<string, ItemInfo> _byName = new();

    public FullNameIndex(IEnumerable<ItemInfo> items)
    {
        foreach (var i in items.Where(i => !i.Types.Contains("preset")))
        {
            var key = ShortNameIndex.Canon(i.Name);
            // Very short names are also words on screen; and a name two items share can't tell them apart.
            if (key.Length < 8) continue;
            if (!_byName.TryAdd(key, i)) _byName[key] = _byName[key] with { Id = "" };
        }
    }

    public ItemInfo? Find(string text) =>
        _byName.TryGetValue(ShortNameIndex.Canon(text), out var i) && i.Id.Length > 0 ? i : null;
}
