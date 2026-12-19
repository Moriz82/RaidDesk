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

        // 1. A full item name close to the mouse.
        LocatedItem? named = null;
        var namedDist = double.MaxValue;
        foreach (var line in page.Lines)
        {
            var words = line.Words;
            for (var i = 0; i < words.Length; i++)
                for (var len = Math.Min(8, words.Length - i); len >= 2; len--)
                {
                    var window = words.AsSpan(i, len).ToArray();
                    var text = string.Join(" ", window.Select(w => w.Text));
                    if (fullNames.Find(text) is not { } item) continue;
                    var x = window.Min(w => w.X);
                    var y = window.Min(w => w.Y);
                    var dist = Math.Max(0, Math.Abs(mouseX - x) - cell * 4) + Math.Abs(mouseY - y);
                    if (dist < cell * 2.5 && dist < namedDist) (named, namedDist) = (new LocatedItem(item, "name", text), dist);
                    break;
                }
        }
        if (named != null) return named;

        // 2. A short-name label whose item covers the mouse. The smallest such item wins (a case's label is
        // further out than the label of the item in front of you).
        var hits = StashMatcher.Match(page, shortNames, new HashSet<string>()).Hits;
        LocatedItem? best = null;
        var bestArea = double.MaxValue;
        var pad = cell * 0.15;
        foreach (var h in hits)
        {
            var key = ShortNameIndex.Canon(h.Text);
            var candidates = shortNames.Exact(key) ?? shortNames.Fuzzy(key) ?? [];
            foreach (var item in candidates)
                foreach (var (w, ht) in new[] { (item.Width, item.Height), (item.Height, item.Width) })
                {
                    var right = h.X + pad;
                    var top = h.Y - pad;
                    var left = right - Math.Max(1, w) * cell - pad;
                    var bottom = top + Math.Max(1, ht) * cell + pad;
                    if (mouseX < left || mouseX > right || mouseY < top || mouseY > bottom) continue;
                    // Items don't overlap, so an item drawn over another item's label is the wrong item (or the
                    // wrong way round).
                    if (hits.Any(o => o != h && Inside(o.X - cell * 0.2, o.Y + cell * 0.2, left + pad, top + pad, right - pad, bottom - pad))) continue;
                    var area = Math.Max(1, w) * Math.Max(1, ht);
                    if (area < bestArea) (best, bestArea) = (new LocatedItem(item, "label", h.Text), area);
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
