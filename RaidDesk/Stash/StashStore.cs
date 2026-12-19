using System.Text.Json;

namespace RaidDesk.Stash;

public sealed class StashPage
{
    public string File { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public Dictionary<string, int> Found { get; set; } = new();
    public int Unread { get; set; }
    /// <summary>Where each name was on screen, to spot the same item on the next screenshot.</summary>
    public List<StashHit> Hits { get; set; } = new();
    /// <summary>Stash square size in pixels on this screenshot.</summary>
    public double Cell { get; set; }
    /// <summary>Items left out because an earlier screenshot of this scan already showed them.</summary>
    public int Repeats { get; set; }
    /// <summary>When the run of screenshots this one belongs to started (shots under 5 minutes apart).</summary>
    public DateTimeOffset? Session { get; set; }
    /// <summary>Taken after the scan, so it updated it instead of adding to it.</summary>
    public bool Update { get; set; }
    /// <summary>The spots on this screenshot it still speaks for: later screenshots take over the spots they show.</summary>
    public List<StashHit>? Owned { get; set; }
    /// <summary>For an update: items whose spots it showed empty or holding something else.</summary>
    public Dictionary<string, int> Removed { get; set; } = new();
}

/// <summary>What one screenshot did to the stash. Kind: new (first page of a scan), page (another page of it),
/// update (taken later; changed only what it shows), rescan (a run of updates big enough to count as a new full scan).</summary>
public sealed record StashAdd(string Kind, Dictionary<string, int> Added, Dictionary<string, int> Removed, int Kept);

/// <summary>What RaidDesk last saw in your stash, for one mode.</summary>
public sealed class StashSnapshot
{
    public DateTimeOffset? ScannedAt { get; set; }
    public List<StashPage> Pages { get; set; } = new();
    /// <summary>Item id to how many you have.</summary>
    public Dictionary<string, int> Items { get; set; } = new();
    /// <summary>Words that looked like item names but weren't recognised; used to improve recognition.</summary>
    public List<string> UnreadSample { get; set; } = new();
}

public sealed class StashFileModel
{
    public int Version { get; set; } = 1;
    public Dictionary<string, StashSnapshot> Modes { get; set; } = new();
}

/// <summary>
/// Stash contents per mode, saved to data\stash.json. Screenshots taken within a few minutes of each
/// other are pages of one scan and add up. Screenshots taken later (after a raid) update the scan: they
/// change only the spots they show. A run of later screenshots as big as most of the scan replaces it.
/// </summary>
public sealed class StashStore
{
    public static readonly TimeSpan SameScan = TimeSpan.FromMinutes(5);
    private const int MaxPages = 300;

    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly StashFileModel _model;

    public StashStore(AppPaths paths)
    {
        _path = Path.Combine(paths.DataDir, "stash.json");
        _model = JsonFile.Read<StashFileModel>(_path) ?? new StashFileModel();
    }

    public event Action? Changed;

    public StashSnapshot Snapshot(string mode)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(Get(mode), JsonFile.Options);
            return JsonSerializer.Deserialize<StashSnapshot>(json, JsonFile.Options)!;
        }
    }

    /// <summary>Adds one screenshot's findings: a page of the scan, or an update to it.</summary>
    public StashAdd AddPage(string mode, StashPage page, IEnumerable<string> unread)
    {
        StashAdd result;
        lock (_lock)
        {
            var s = Get(mode);
            EnsureOwned(s);
            var last = s.Pages.Count > 0 ? s.Pages[^1] : null;
            var sameRun = last != null && (page.At - last.At).Duration() <= SameScan;
            page.Session = sameRun ? last!.Session : page.At;

            if (last == null || (sameRun && !last.Update))
            {
                // A page of the scan. Overlapping screenshots and windows left open: count each item once.
                var fresh = page.Hits.Count > 0 && page.Cell > 0
                    ? StashMatcher.NewOnly(s.Pages.Where(p => p.Session == page.Session).Select(p => (IReadOnlyList<StashHit>)p.Hits), page.Hits, page.Cell)
                    : page.Hits;
                page.Repeats = page.Hits.Sum(h => h.Count) - fresh.Sum(h => h.Count);
                if (page.Hits.Count > 0) page.Found = Sum(fresh);
                page.Owned = fresh.ToList();
                s.Pages.Add(page);
                foreach (var (id, n) in page.Found) s.Items[id] = s.Items.GetValueOrDefault(id) + n;
                result = new StashAdd(last == null ? "new" : "page", page.Found, [], page.Repeats);
            }
            else
            {
                // Taken after the scan: change only what this screenshot shows.
                page.Update = true;
                var height = page.Cell > 0 ? page.Cell * 1080 / 63 : 1440;
                var earlier = s.Pages.AsEnumerable().Reverse().Select(p => p.Owned ??= []).ToList();
                var diff = StashMatcher.Supersede(earlier, page.Hits, Math.Max(page.Cell, 1), height);
                page.Owned = page.Hits.ToList();
                page.Found = Sum(diff.Added);
                page.Removed = Sum(diff.Gone);
                page.Repeats = diff.Kept.Sum(k => k.Now.Count);
                foreach (var (id, n) in page.Found) Adjust(s, id, n);
                foreach (var (id, n) in page.Removed) Adjust(s, id, -n);
                foreach (var (now, before) in diff.Kept) Adjust(s, now.ItemId, now.Count - before.Count);
                s.Pages.Add(page);
                result = new StashAdd("update", page.Found, page.Removed, diff.Kept.Count);

                // A run of later screenshots covering most of the stash is a new full scan: start over from it.
                var run = s.Pages.Count(p => p.Session == page.Session);
                var before2 = s.Pages.Count(p => p.Session != page.Session);
                if (run >= Math.Max(6, (int)Math.Ceiling(before2 * 0.6)))
                {
                    Rebuild(s, s.Pages.Where(p => p.Session == page.Session).ToList());
                    result = result with { Kind = "rescan" };
                }
            }
            if (s.Pages.Count > MaxPages) s.Pages.RemoveRange(0, s.Pages.Count - MaxPages);

            foreach (var word in unread)
            {
                if (s.UnreadSample.Count >= 200) break;
                if (!s.UnreadSample.Contains(word)) s.UnreadSample.Add(word);
            }
            s.ScannedAt = page.At;
            Save();
        }
        Changed?.Invoke();
        return result;
    }

    private static Dictionary<string, int> Sum(IEnumerable<StashHit> hits) =>
        hits.GroupBy(h => h.ItemId).ToDictionary(g => g.Key, g => g.Sum(h => h.Count));

    private static void Adjust(StashSnapshot s, string id, int by)
    {
        if (by == 0) return;
        var n = s.Items.GetValueOrDefault(id) + by;
        if (n <= 0) s.Items.Remove(id);
        else s.Items[id] = n;
    }

    /// <summary>Scans saved before updates existed: work out which spots each page speaks for, as the scan counted them.</summary>
    private static void EnsureOwned(StashSnapshot s)
    {
        if (s.Pages.Count == 0 || s.Pages.All(p => p.Owned != null && p.Session != null)) return;
        var session = s.Pages[0].Session ?? s.Pages[0].At;
        for (var i = 0; i < s.Pages.Count; i++)
        {
            var p = s.Pages[i];
            p.Session ??= session;
            if (p.Owned != null) continue;
            p.Owned = p.Cell > 0
                ? StashMatcher.NewOnly(s.Pages.Take(i).Where(e => e.Session == p.Session).Select(e => (IReadOnlyList<StashHit>)e.Hits), p.Hits, p.Cell)
                : p.Hits.ToList();
        }
    }

    /// <summary>Counts the stash from these pages alone, as one scan.</summary>
    private static void Rebuild(StashSnapshot s, List<StashPage> pages)
    {
        s.Pages.Clear();
        s.Items.Clear();
        foreach (var p in pages)
        {
            var fresh = p.Cell > 0 ? StashMatcher.NewOnly(s.Pages.Select(e => (IReadOnlyList<StashHit>)e.Hits), p.Hits, p.Cell) : p.Hits;
            p.Update = false;
            p.Removed = [];
            p.Owned = fresh.ToList();
            p.Found = Sum(fresh);
            p.Repeats = p.Hits.Sum(h => h.Count) - fresh.Sum(h => h.Count);
            s.Pages.Add(p);
            foreach (var (id, n) in p.Found) s.Items[id] = s.Items.GetValueOrDefault(id) + n;
        }
    }

    public void SetCount(string mode, string itemId, int count)
    {
        lock (_lock)
        {
            var s = Get(mode);
            if (count <= 0) s.Items.Remove(itemId);
            else s.Items[itemId] = count;
            s.ScannedAt ??= DateTimeOffset.Now;
            Save();
        }
        Changed?.Invoke();
    }

    public void Clear(string mode)
    {
        lock (_lock)
        {
            _model.Modes[GameModes.Normalize(mode)] = new StashSnapshot();
            Save();
        }
        Changed?.Invoke();
    }

    private StashSnapshot Get(string mode)
    {
        mode = GameModes.Normalize(mode);
        if (!_model.Modes.TryGetValue(mode, out var s)) _model.Modes[mode] = s = new StashSnapshot();
        return s;
    }

    private void Save() => JsonFile.Write(_path, _model);
}
