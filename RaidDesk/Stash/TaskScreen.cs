using System.Text.RegularExpressions;
using RaidDesk.GameData;

namespace RaidDesk.Stash;

/// <summary>One row of the Tasks list. Status is active, ready (objectives done, not handed in yet) or failed.</summary>
public sealed record TaskSeen(string Text, string Status, string? TaskId, string? ChapterId, double Y);

/// <summary>An objective count read off the open quest ("0/3").</summary>
public sealed record ObjectiveSeen(string ObjectiveId, int Done, string Text);

/// <summary>Where the tick would be if this objective of the open quest is finished: just right of its text (and count).</summary>
public sealed record TickArea(string ObjectiveId, OcrRect Area);

/// <param name="ProgressX">Middle of the Progress column, where each row's bar sits; null when the header wasn't read.</param>
/// <param name="Cell">One stash cell in this screenshot's pixels; the menus scale with it.</param>
public sealed record TaskScreenRead(List<TaskSeen> Rows, TaskSeen? Open, List<ObjectiveSeen> Objectives,
    double? ProgressX = null, double Cell = 0, List<TickArea>? Ticks = null)
{
    /// <summary>
    /// Pixels of tick blue (from <c>ocr.ps1 -Ticks</c>) that mean a tick is there. A tick has about 180 at 1440p,
    /// an objective without one none.
    /// </summary>
    public int TickPixels => (int)Math.Ceiling(40 * Math.Pow(Cell / 84.0, 2));

    /// <summary>
    /// Where a row's progress bar is: under its percent label, level with the status word and a little below.
    /// Wider and taller than the bar so it's found even when the row was read a few pixels off.
    /// </summary>
    public OcrRect? BarArea(TaskSeen row) => ProgressX is { } x && Cell > 0
        ? new OcrRect(x - Cell * 1.5, row.Y - Cell * 0.3, Cell * 3, Cell * 1.3)
        : null;
}

/// <summary>
/// Reads the character screen's Tasks tab from a screenshot: each row's quest name and status ("active!"),
/// and for the quest that's open underneath its row, objective counts such as "0/3" and where each objective's
/// tick would be (the tick is a picture: it's found by its colour, see <see cref="TickArea"/>).
/// </summary>
public static partial class TaskScreen
{
    [GeneratedRegex(@"^([\dØøOo]{1,4})/(\d{1,4})$")]
    private static partial Regex CountRx();

    private sealed record Columns(double Y, double NameLeft, double NameRight, double StatusX, double ProgressX);

    /// <summary>
    /// The percent a bar this full stands for, or null when it couldn't be measured. The game rounds down
    /// (7 of 8 shows 87%, 2 of 3 shows 66%), but a bar is only so many pixels wide, so a little slack goes up first.
    /// </summary>
    public static int? Percent(double fill) => fill < 0 || double.IsNaN(fill)
        ? null
        : Math.Clamp((int)Math.Floor(fill * 100 + 0.2), 0, 100);

    /// <summary>The Tasks tab has a column header row: Trader, Type, Class, Task, Location, Status, Progress.</summary>
    public static bool IsTaskScreen(IEnumerable<OcrPage> passes) => passes.Any(p => Header(p) != null);

    private static Columns? Header(OcrPage page)
    {
        var words = page.Lines.SelectMany(l => l.Words).ToList();
        OcrWord? Find(string key, double? nearY = null) => words.FirstOrDefault(w =>
            ShortNameIndex.Canon(w.Text) == key && (nearY == null || Math.Abs(w.Y - nearY.Value) <= 12));
        foreach (var status in words.Where(w => ShortNameIndex.Canon(w.Text) == "STATUS"))
        {
            var location = Find("LOCATION", status.Y);
            var progress = Find("PROGRESS", status.Y);
            if (location == null || progress == null) continue;
            var left = Find("CLASS", status.Y) is { } c ? c.Right + 10 : 0;
            return new Columns(status.Y, left, location.X - 30, status.X, progress.X + progress.W / 2);
        }
        return null;
    }

    private static string? StatusOf(string text)
    {
        var key = ShortNameIndex.Canon(text);
        if (key.StartsWith("ACTIV")) return "active";
        if (key.StartsWith("COMPLET") || key.StartsWith("SUCCE")) return "ready";
        if (key.StartsWith("FAIL")) return "failed";
        return null;
    }

    /// <param name="chapters">Story chapters (id, name): the Story tab lists them like quests.</param>
    /// <param name="faction">USEC or BEAR when known, to tell apart quests that share a name.</param>
    /// <param name="running">Quests already known to be running (e.g. from the logs): when several share a name
    /// ("New Beginning" is four quests), the one of them that's running is the one on screen.</param>
    public static TaskScreenRead Read(IReadOnlyList<OcrPage> passes, IEnumerable<TaskInfo> tasks,
        IEnumerable<(string Id, string Name)> chapters, string? faction, IReadOnlySet<string>? running = null)
    {
        var names = new NameIndex(tasks, chapters, faction, running);
        var rows = new List<TaskSeen>();
        var statusYs = new List<double>();
        double? objectivesY = null, rewardsY = null;
        var objectiveLines = new List<(OcrPage Page, double Cell)>();
        double? progressX = null;
        double screenCell = 0;

        foreach (var page in passes)
        {
            var cols = Header(page);
            if (cols == null) continue;
            var cell = StashMatcher.CellSize(page.Height);
            progressX ??= cols.ProgressX;
            screenCell = cell;
            var words = page.Lines.SelectMany(l => l.Words).ToList();

            foreach (var w in words)
            {
                if (Math.Abs(w.X - cols.StatusX) > cell * 1.5 || w.Y < cols.Y + cell * 0.3) continue;
                var status = StatusOf(w.Text);
                if (status == null) continue;
                statusYs.Add(w.Y);

                // The name sits in the Task column of the same row (two lines when it's long).
                var nameWords = words
                    .Where(n => n.X >= cols.NameLeft && n.Right <= cols.NameRight && Math.Abs(n.Y - w.Y) < cell * 0.45)
                    .OrderBy(n => Math.Round(n.Y / (cell * 0.2))).ThenBy(n => n.X)
                    .ToList();
                if (nameWords.Count == 0) continue;
                var text = string.Join(" ", nameWords.Select(n => n.Text));
                var (taskId, chapterId) = names.Find(text);
                if (taskId == null && chapterId == null) continue;
                if (rows.Any(r => r.TaskId == taskId && r.ChapterId == chapterId)) continue;
                rows.Add(new TaskSeen(text, status, taskId, chapterId, w.Y));
            }

            foreach (var line in page.Lines)
            {
                var key = ShortNameIndex.Canon(string.Join("", line.Words.Select(x => x.Text)));
                var y = line.Words.Min(x => x.Y);
                if (key.StartsWith("OBJECTIVE") && key.Length <= 12) objectivesY ??= y;
                else if (key == "REWARDS") rewardsY ??= y;
            }
            objectiveLines.Add((page, cell));
        }

        // The open quest is the row right above its objectives; if that row couldn't be read, nothing is open.
        TaskSeen? open = null;
        var above = objectivesY is { } oy ? statusYs.Where(y => y < oy).ToList() : [];
        if (above.Count > 0)
        {
            var lastY = above.Max();
            open = rows.FirstOrDefault(r => Math.Abs(r.Y - lastY) < 20 && r.TaskId != null);
        }

        var objectives = new List<ObjectiveSeen>();
        var ticks = new List<TickArea>();
        if (open != null && objectivesY is { } top)
        {
            var task = names.Task(open.TaskId!);
            var bottom = rewardsY ?? double.MaxValue;
            foreach (var (page, cell) in objectiveLines)
            {
                var all = page.Lines.SelectMany(l => l.Words).ToList();
                foreach (var line in page.Lines)
                {
                    var y = line.Words.Min(x => x.Y);
                    if (y <= top + 5 || y >= bottom - 5) continue;
                    var text = string.Join(" ", line.Words.Select(x => x.Text));
                    if (text.Count(char.IsLetter) < 6) continue;
                    var objective = BestObjective(task, text);
                    if (objective == null) continue;
                    // The count sits at the right end of the objective's bar, level with its text; the tick after both.
                    var mid = y + line.Words.Max(z => z.H) / 2;
                    var row = all.Where(x => Math.Abs(x.Y + x.H / 2 - mid) < cell * 0.3).ToList();
                    var countWord = row.FirstOrDefault(x => CountRx().IsMatch(x.Text));

                    if (!ticks.Any(t => t.ObjectiveId == objective.Id))
                    {
                        // Measured from the last real word: the tick itself sometimes reads as a stray "v".
                        var textRight = line.Words.Where(x => x.Text.Count(char.IsLetterOrDigit) >= 2).Select(x => x.Right).DefaultIfEmpty(line.Words.Max(x => x.Right)).Max();
                        var rowRight = Math.Min(Math.Max(textRight, row.Select(x => x.Right).DefaultIfEmpty(textRight).Max()), textRight + cell * 8);
                        ticks.Add(new TickArea(objective.Id, new OcrRect(textRight, mid - cell * 0.3, rowRight - textRight + cell * 0.7, cell * 0.6)));
                    }

                    if (countWord == null || objectives.Any(o => o.ObjectiveId == objective.Id)) continue;
                    var count = CountRx().Match(countWord.Text);
                    var done = int.Parse(Regex.Replace(count.Groups[1].Value, "[ØøOo]", "0"));
                    objectives.Add(new ObjectiveSeen(objective.Id, Math.Min(done, objective.Count), text));
                }
            }
        }
        return new TaskScreenRead(rows, open, objectives, progressX, screenCell, ticks);
    }

    private static TaskObjective? BestObjective(TaskInfo task, string text)
    {
        var seen = Tokens(text);
        TaskObjective? best = null;
        double bestScore = 0, second = 0;
        foreach (var o in task.Objectives)
        {
            var want = Tokens(o.Description);
            if (want.Count == 0) continue;
            var score = want.Count(seen.Contains) / (double)want.Count;
            if (score > bestScore) { second = bestScore; bestScore = score; best = o; }
            else if (score > second) second = score;
        }
        return bestScore >= 0.6 && bestScore > second ? best : null;
    }

    private static HashSet<string> Tokens(string s) =>
        s.Split([' ', ':', ',', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Select(ShortNameIndex.Canon).Where(t => t.Length >= 2).ToHashSet();

    /// <summary>Quest and chapter names, matched with a little room for OCR slips.</summary>
    private sealed class NameIndex
    {
        private readonly Dictionary<string, List<TaskInfo>> _tasks = new();
        private readonly Dictionary<string, string> _chapters = new();
        private readonly Dictionary<string, TaskInfo> _byId = new();
        private readonly string? _faction;
        private readonly IReadOnlySet<string>? _running;

        public NameIndex(IEnumerable<TaskInfo> tasks, IEnumerable<(string Id, string Name)> chapters, string? faction, IReadOnlySet<string>? running)
        {
            _faction = faction;
            _running = running;
            foreach (var t in tasks)
            {
                _byId[t.Id] = t;
                var key = ShortNameIndex.Canon(t.Name);
                if (key.Length < 3) continue;
                if (!_tasks.TryGetValue(key, out var list)) _tasks[key] = list = [];
                list.Add(t);
            }
            foreach (var (id, name) in chapters)
            {
                var key = ShortNameIndex.Canon(name);
                if (key.Length >= 3) _chapters.TryAdd(key, id);
            }
        }

        public TaskInfo Task(string id) => _byId[id];

        public (string? TaskId, string? ChapterId) Find(string text)
        {
            var key = ShortNameIndex.Canon(text);
            if (key.Length < 3) return (null, null);
            var exact = Lookup(key);
            if (exact.TaskId != null || exact.ChapterId != null) return exact;

            // One slip per 6 letters, and only when a single name is that close.
            var allowed = key.Length / 6;
            if (allowed == 0) return (null, null);
            string? best = null;
            int bestD = int.MaxValue, ties = 0;
            foreach (var k in _tasks.Keys.Concat(_chapters.Keys))
            {
                if (Math.Abs(k.Length - key.Length) > allowed) continue;
                var d = Distance(key, k, allowed);
                if (d < bestD) { bestD = d; best = k; ties = 1; }
                else if (d == bestD) ties++;
            }
            return best != null && bestD <= allowed && ties == 1 ? Lookup(best) : (null, null);
        }

        private (string? TaskId, string? ChapterId) Lookup(string key)
        {
            if (_chapters.TryGetValue(key, out var chapter) && !_tasks.ContainsKey(key)) return (null, chapter);
            if (!_tasks.TryGetValue(key, out var list)) return (null, null);
            var fits = list.Where(t => _faction == null || t.Faction is not ("USEC" or "BEAR") || t.Faction == _faction).ToList();
            if (fits.Count > 1 && _running != null && fits.Count(t => _running.Contains(t.Id)) == 1)
                fits = fits.Where(t => _running.Contains(t.Id)).ToList();
            return fits.Count == 1 ? (fits[0].Id, null) : (null, null); // same name twice: can't tell which
        }

        private static int Distance(string a, string b, int cap)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) prev[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                var rowMin = cur[0];
                for (var j = 1; j <= b.Length; j++)
                {
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    rowMin = Math.Min(rowMin, cur[j]);
                }
                if (rowMin > cap) return cap + 1;
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }
    }
}
