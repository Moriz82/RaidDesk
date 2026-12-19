using System.Threading.Channels;
using RaidDesk.GameData;
using RaidDesk.Live;
using RaidDesk.Planning;

namespace RaidDesk.Stash;

/// <summary>
/// Reads stash and inventory screenshots you take in menus with Tarkov's own screenshot key.
/// The picture file is read once with Windows' text recognition; the game itself is never touched.
/// </summary>
public sealed class StashScanner : BackgroundService
{
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly StashStore _stash;
    private readonly GameDataService _data;
    private readonly ProgressStore _progress;
    private readonly LiveState _live;
    private readonly EventHub _hub;
    private readonly StoryData _story;
    private readonly ILogger<StashScanner> _log;
    private ShortNameIndex? _index;
    private GameDataSnapshot? _indexFor;

    public StashScanner(StashStore stash, GameDataService data, ProgressStore progress, LiveState live, EventHub hub, StoryData story, ILogger<StashScanner> log)
    {
        _stash = stash;
        _data = data;
        _progress = progress;
        _live = live;
        _hub = hub;
        _story = story;
        _log = log;
    }

    /// <summary>idle, reading or error.</summary>
    public string Status { get; private set; } = "idle";
    public string? LastError { get; private set; }
    public string? LastFile { get; private set; }

    public void Enqueue(string path) => _queue.Writer.TryWrite(path);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _tasksOnly = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the picture only if it's a Tasks screen; a stash screenshot is skipped and the stash left alone.</summary>
    public void EnqueueTasksOnly(string path)
    {
        _tasksOnly[path] = 0;
        _queue.Writer.TryWrite(path);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var path in _queue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await ScanAsync(path, ct);
                LastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Stash scan failed for {Path}", path);
                LastError = ex.Message;
                _live.AddFeed("error", $"Couldn't read {Path.GetFileName(path)}: {ex.Message}");
            }
            finally
            {
                Status = LastError == null ? "idle" : "error";
                _hub.Publish("stash");
                _hub.Publish("state");
            }
        }
    }

    private async Task ScanAsync(string path, CancellationToken ct)
    {
        // Right after RaidDesk starts, game data may still be downloading: wait for it rather than fail.
        for (var i = 0; _data.Current == null && i < 360; i++) await Task.Delay(500, ct);
        var data = _data.Current ?? throw new InvalidOperationException("game data didn't load within 3 minutes");
        Status = "reading";
        LastFile = Path.GetFileName(path);
        _hub.Publish("state");

        await WaitUntilWritten(path, ct);
        var tasksOnly = _tasksOnly.TryRemove(path, out _);
        var passes = await OcrRunner.ReadPassesAsync(path, ct);
        var page = passes[0];
        if (TaskScreen.IsTaskScreen(passes))
        {
            await ApplyTasksAsync(data, path, passes, ct);
            return;
        }
        if (tasksOnly) return;
        if (!StashMatcher.IsStashScreen(passes))
        {
            _live.AddFeed("stash", $"Skipped {LastFile}: it isn't a stash or Tasks screen.");
            return;
        }

        if (!ReferenceEquals(_indexFor, data))
        {
            _index = new ShortNameIndex(data.Items.Values);
            _indexFor = data;
        }
        var mode = _live.Mode;
        var preferred = Planner.NeededItemIds(data, _progress.Snapshot(mode));
        // Rows that came back as junk get a second, closer look, read alongside the full-picture passes.
        var strips = StashMatcher.JunkStrips(passes);
        var extra = strips.Count > 0 ? await OcrRunner.ReadStripsAsync(path, strips, ct) : [];
        var match = StashMatcher.MatchPasses([.. passes, .. extra], _index!, preferred);

        var stashPage = new StashPage
        {
            File = Path.GetFileName(path),
            // When it was taken, not when it was read: re-reading old screenshots keeps scans and later updates apart.
            At = new DateTimeOffset(File.GetLastWriteTime(path)),
            Found = match.Items,
            Unread = match.Unmatched.Count,
            Hits = match.Hits,
            Cell = StashMatcher.CellSize(page.Height),
        };
        var add = _stash.AddPage(mode, stashPage, match.Unmatched);

        if (match.Hits.Count == 0)
        {
            _live.AddFeed("stash", $"Read {LastFile}, but found no item names in it. Take stash screenshots from the character or stash screen.");
            return;
        }
        var total = add.Added.Values.Sum();
        var needed = add.Added.Keys.Count(preferred.Contains);
        var repeats = add.Kept > 0 ? $" ({add.Kept} already counted from the last screenshot)" : "";
        _live.AddFeed("stash", add.Kind switch
        {
            "new" => $"New stash scan: {total} items, {needed} kinds needed for quests or Hideout.",
            "page" => $"Added to stash scan: {total} items, {needed} kinds needed for quests or Hideout{repeats}.",
            "rescan" => "These screenshots cover most of your stash, so they're now your stash scan; the older one was dropped.",
            _ => $"Stash updated from {LastFile}: {Changes(data, add)}.",
        });
    }

    private static string Changes(GameDataSnapshot data, StashAdd add)
    {
        static string List(GameDataSnapshot d, Dictionary<string, int> items, string sign) =>
            string.Join(", ", items.OrderByDescending(x => x.Value).Take(5).Select(x => $"{sign}{x.Value} {d.ItemName(x.Key)}"))
            + (items.Count > 5 ? $" and {items.Count - 5} more" : "");
        var parts = new List<string>();
        if (add.Added.Count > 0) parts.Add(List(data, add.Added, "+"));
        if (add.Removed.Count > 0) parts.Add(List(data, add.Removed, "−"));
        if (parts.Count == 0) parts.Add("nothing new");
        if (add.Kept > 0) parts.Add($"{add.Kept} unchanged");
        return string.Join("; ", parts);
    }

    // A screenshot of the Tasks tab: what it shows is the game's own word on which quests are running.
    private async Task ApplyTasksAsync(GameDataSnapshot data, string path, IReadOnlyList<OcrPage> passes, CancellationToken ct)
    {
        var mode = _live.Mode;
        var p = _progress.Snapshot(mode);
        var running = p.Tasks.Where(t => t.Value.Status == "active").Select(t => t.Key).ToHashSet();
        var read = TaskScreen.Read(passes, data.Tasks.Values, _story.ChapterNames(), p.Faction, running);
        // When it was taken: re-reading an old screenshot mustn't undo what the logs or you recorded after it,
        // and only ever moves progress forward.
        var shotAt = new DateTimeOffset(File.GetLastWriteTime(path));
        var old = DateTimeOffset.Now - shotAt > TimeSpan.FromMinutes(10);
        var changed = new List<string>();

        // Each quest row's Progress bar: how far along it is, objectives you've done in raid included.
        var barRows = read.Rows.Where(r => r.TaskId != null && r.Status != "failed" && read.BarArea(r) != null).ToList();
        double[] fills = [];
        if (barRows.Count > 0)
        {
            try
            {
                fills = await OcrRunner.ReadBarsAsync(path, [.. barRows.Select(r => read.BarArea(r)!)], ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Reading the progress bars in {Path} failed", path);
            }
        }
        var moved = new List<string>();
        for (var i = 0; i < barRows.Count && i < fills.Length; i++)
        {
            if (TaskScreen.Percent(fills[i]) is not { } pct) continue;
            var id = barRows[i].TaskId!;
            var before = p.Percent.TryGetValue(id, out var b) ? b : (int?)null;
            if (before == pct || (old && before > pct)) continue;
            _progress.SetPercent(mode, id, pct);
            if (pct > 0 || before > 0) moved.Add($"{data.Tasks[id].Name} {before ?? 0}% → {pct}%");
        }

        foreach (var row in read.Rows)
        {
            if (row.ChapterId != null)
            {
                if (row.Status == "failed" || p.Story.Chapters.GetValueOrDefault(row.ChapterId) == "active") continue;
                _progress.SetChapter(mode, row.ChapterId, "active");
                changed.Add(row.Text);
                continue;
            }
            var task = data.Tasks[row.TaskId!];
            // "Completed!" in the list means the objectives are done but it hasn't been handed in yet.
            var status = row.Status == "ready" ? "active" : row.Status;
            var had = p.Tasks.GetValueOrDefault(task.Id);
            if (had != null && had.At > shotAt) continue; // recorded after this screenshot was taken
            if (had?.Status != status) changed.Add(task.Name);
            // Seen on screen is the freshest word on it, even when the logs already said the same.
            if (had?.Status != status || had.Source != "screenshot") _progress.SetTask(mode, task.Id, status, "screenshot", shotAt);
            if (row.Status == "ready")
            {
                foreach (var o in task.Objectives.Where(o => p.Objectives.GetValueOrDefault(o.Id) < o.Count))
                    _progress.SetObjective(mode, o.Id, o.Count);
            }
        }

        var counts = 0;
        foreach (var o in read.Objectives.Where(o => old ? p.Objectives.GetValueOrDefault(o.ObjectiveId) < o.Done : p.Objectives.GetValueOrDefault(o.ObjectiveId) != o.Done))
        {
            _progress.SetObjective(mode, o.ObjectiveId, o.Done);
            counts++;
        }

        // Ticks after the open quest's objectives: each one is an objective you've finished.
        var ticked = new List<string>();
        if (read.Open?.TaskId is { } openId && read.Ticks is { Count: > 0 } areas)
        {
            int[] blue = [];
            try
            {
                blue = await OcrRunner.ReadTicksAsync(path, [.. areas.Select(a => a.Area)], ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Reading the objective ticks in {Path} failed", path);
            }
            var task = data.Tasks[openId];
            for (var i = 0; i < areas.Count && i < blue.Length; i++)
            {
                if (blue[i] < read.TickPixels) continue;
                var o = task.Objectives.FirstOrDefault(x => x.Id == areas[i].ObjectiveId);
                if (o == null || _progress.Snapshot(mode).Objectives.GetValueOrDefault(o.Id) >= o.Count) continue;
                _progress.SetObjective(mode, o.Id, o.Count);
                ticked.Add(o.Description);
            }
        }

        var what = read.Rows.Count == 0 ? "no quest names it could match" : $"{read.Rows.Count} quest(s)";
        var news = changed.Count == 0 ? "nothing new" : $"newly marked: {string.Join(", ", changed.Take(6))}{(changed.Count > 6 ? $" +{changed.Count - 6} more" : "")}";
        _live.AddFeed("task", $"Read your Tasks screen ({LastFile}): {what}, {news}{(counts > 0 ? $", {counts} objective count(s) updated" : "")}.");
        if (moved.Count > 0)
            _live.AddFeed("task", $"Progress: {string.Join(", ", moved.Take(6))}{(moved.Count > 6 ? $" +{moved.Count - 6} more" : "")}.");
        if (ticked.Count > 0)
            _live.AddFeed("task", $"Ticked in game, now marked done ({data.Tasks[read.Open!.TaskId!].Name}): {string.Join("; ", ticked.Take(4))}{(ticked.Count > 4 ? $" +{ticked.Count - 4} more" : "")}.");

        var shot = Interlocked.Increment(ref _taskShots);
        if (!p.SweepAuto) _ = SweepWhenDoneAsync(shot);
    }

    private int _taskShots;

    // The first time you screenshot your whole Tasks tab, work out which quests you've finished once you're done
    // (no new Tasks screenshot for 90 seconds). After that it only runs from the Quests page, because a quest
    // that unlocks later and you haven't taken yet would look finished.
    private async Task SweepWhenDoneAsync(int shot)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(90));
            if (shot != Volatile.Read(ref _taskShots) || _queue.Reader.Count > 0 || Status == "reading") return;
            if (_data.Current is not { } data) return;
            var mode = _live.Mode;
            var p = _progress.Snapshot(mode);
            if (p.SweepAuto || p.Level == null || p.Tasks.Count(t => t.Value.Source == "screenshot") < 10) return;
            var found = Planner.SweepFinished(data, p);
            _progress.ReplaceSweep(mode, found, DateTimeOffset.Now, auto: true);
            _live.AddFeed("task", $"Your Tasks screenshots show {found.Count} quests you've finished (unlocked for you, not on the tab). Wrong one? Reset it on the Quests page.");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Working out finished quests failed");
        }
    }

    // The game may still be writing the PNG when it appears; wait until its size stops changing.
    private static async Task WaitUntilWritten(string path, CancellationToken ct)
    {
        long last = -1;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(250, ct);
            long size;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (IOException)
            {
                continue;
            }
            if (size > 0 && size == last) return;
            last = size;
        }
    }
}
