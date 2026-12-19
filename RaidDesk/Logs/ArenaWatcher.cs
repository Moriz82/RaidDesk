using System.Globalization;
using System.Text.RegularExpressions;
using RaidDesk.Live;

namespace RaidDesk.Logs;

public abstract record ArenaEvent(DateTimeOffset At);
public sealed record ArenaSessionStart(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaMatchingStart(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaServerFound(DateTimeOffset At, string Map, string Mode) : ArenaEvent(At);
public sealed record ArenaGameplay(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaDeath(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaMatchEnd(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaMenu(DateTimeOffset At) : ArenaEvent(At);
public sealed record ArenaCancelled(DateTimeOffset At) : ArenaEvent(At);

/// <summary>
/// Reads lines of Arena's lifecycle log ("...|Info|lifecycle|Server found. ... map: Arena_Bowl mode: CheckPoint").
/// Checked against Arena 0.6.3 logs.
/// </summary>
public static partial class ArenaParser
{
    [GeneratedRegex(@"\bmap: (?<map>\S+) mode: (?<mode>\S+)")]
    private static partial Regex ServerFoundRx();

    public static ArenaEvent? Parse(LogEntry e)
    {
        // Message is "version|level|category|text".
        var parts = e.Message.Split('|', 4);
        if (parts.Length < 4 || parts[2] != "lifecycle") return null;
        var text = parts[3].Trim();

        if (text.StartsWith("Server found", StringComparison.Ordinal))
        {
            var m = ServerFoundRx().Match(text);
            return m.Success ? new ArenaServerFound(e.At, m.Groups["map"].Value, m.Groups["mode"].Value) : null;
        }
        return text switch
        {
            _ when text.StartsWith("Authorised with account", StringComparison.Ordinal) => new ArenaSessionStart(e.At),
            "ApplicationState: Matching" => new ArenaMatchingStart(e.At),
            "ApplicationState: Gameplay" => new ArenaGameplay(e.At),
            "ApplicationState: Idle" => new ArenaMenu(e.At),
            "GameplayState: Dead" => new ArenaDeath(e.At),
            "GameplayState: MatchEnd" => new ArenaMatchEnd(e.At),
            _ when text.StartsWith("Matching cancelled", StringComparison.Ordinal) => new ArenaCancelled(e.At),
            _ => null,
        };
    }
}

public static partial class ArenaNames
{
    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z0-9])|(?<=[0-9])(?=[A-Z])")]
    private static partial Regex WordBreakRx();

    /// <summary>"Arena_LabsReplica" → "Labs Replica", "Arena_Bay5" → "Bay 5".</summary>
    public static string Map(string raw)
    {
        var s = raw.StartsWith("Arena_", StringComparison.OrdinalIgnoreCase) ? raw[6..] : raw;
        return WordBreakRx().Replace(s, " ").Replace('_', ' ').Trim();
    }

    /// <summary>"SniperPointRND" → "SniperPoint". The rest are shown as the game names them.</summary>
    public static string Mode(string raw) => raw.EndsWith("RND", StringComparison.Ordinal) ? raw[..^3] : raw;
}

/// <summary>Turns Arena lifecycle events into matches. Pure, so tests can drive it with log lines.</summary>
public static class ArenaTracker
{
    public static readonly TimeSpan StaleMatch = TimeSpan.FromMinutes(60);

    /// <param name="feed">Called with (text, time) for the activity feed.</param>
    public static bool Apply(ArenaFile f, ArenaEvent ev, Action<string, DateTimeOffset>? feed = null)
    {
        var cur = f.Current;
        switch (ev)
        {
            case ArenaSessionStart s:
                // A new Arena session: anything still open from the last one never got its end.
                Close(f, s.At, feed, finished: false);
                f.Phase = ArenaPhase.Menu;
                return true;

            case ArenaMatchingStart:
                if (cur?.StartedAt != null) return false; // "Matching" also shows up between rounds of a reconnect
                f.Current = null;
                f.Phase = ArenaPhase.Matching;
                return true;

            case ArenaServerFound sf:
                if (cur?.StartedAt != null) Close(f, sf.At, feed, finished: false);
                f.Current = new ArenaMatch
                {
                    Id = sf.At.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                    Map = sf.Map,
                    Mode = sf.Mode,
                    FoundAt = sf.At,
                };
                f.Phase = ArenaPhase.Loading;
                return true;

            case ArenaGameplay g:
                if (cur == null) return false;
                if (cur.StartedAt == null)
                {
                    cur.StartedAt = g.At;
                    feed?.Invoke($"Arena: {ArenaNames.Mode(cur.Mode)} on {ArenaNames.Map(cur.Map)} started", g.At);
                }
                f.Phase = ArenaPhase.InMatch;
                return true;

            case ArenaDeath:
                if (cur?.StartedAt == null) return false;
                cur.Deaths++;
                return true;

            case ArenaMatchEnd e:
                if (cur?.StartedAt == null) return false;
                Close(f, e.At, feed, finished: true);
                f.Phase = ArenaPhase.Menu;
                return true;

            case ArenaMenu m:
                if (cur?.StartedAt != null) Close(f, m.At, feed, finished: false);
                f.Current = null;
                f.Phase = ArenaPhase.Menu;
                return true;

            case ArenaCancelled:
                if (cur?.StartedAt != null) return false;
                f.Current = null;
                f.Phase = ArenaPhase.Menu;
                return true;
        }
        return false;
    }

    /// <summary>A match with no end for an hour: the game closed or crashed in it.</summary>
    public static bool ExpireStale(ArenaFile f, DateTimeOffset now, Action<string, DateTimeOffset>? feed = null)
    {
        var cur = f.Current;
        if (cur == null) return false;
        var since = cur.StartedAt ?? cur.FoundAt;
        if (now - since < StaleMatch) return false;
        if (cur.StartedAt != null) Close(f, since + StaleMatch, feed, finished: false);
        f.Current = null;
        f.Phase = ArenaPhase.Menu;
        return true;
    }

    private static void Close(ArenaFile f, DateTimeOffset at, Action<string, DateTimeOffset>? feed, bool finished)
    {
        var cur = f.Current;
        f.Current = null;
        if (cur?.StartedAt == null) return;
        cur.EndedAt = at;
        cur.Finished = finished;
        if (f.Matches.All(m => m.Id != cur.Id)) f.Matches.Add(cur);
        var minutes = Math.Max(1, (int)Math.Round((at - cur.StartedAt.Value).TotalMinutes));
        var what = $"{ArenaNames.Mode(cur.Mode)} on {ArenaNames.Map(cur.Map)}, {minutes} min, {cur.Deaths} {(cur.Deaths == 1 ? "death" : "deaths")}";
        feed?.Invoke(finished ? $"Arena match over: {what}" : $"Left an Arena match: {what}", at);
    }
}

/// <summary>
/// Follows Arena's lifecycle log (read-only, shared, never written) and records matches.
/// Like the EFT log reader, it never touches the game process.
/// </summary>
public sealed partial class ArenaWatcher : BackgroundService
{
    private const string DefaultFolder = @"C:\Battlestate Games\Escape from Tarkov Arena";

    [GeneratedRegex(@"^log_(?<y>\d{4})\.(?<mo>\d{2})\.(?<d>\d{2})_(?<h>\d{1,2})-(?<mi>\d{2})-(?<s>\d{2})")]
    private static partial Regex FolderRx();

    private readonly SettingsStore _settings;
    private readonly ArenaStore _store;
    private readonly LiveState _live;
    private readonly EventHub _hub;
    private readonly ILogger<ArenaWatcher> _log;
    private readonly Dictionary<string, LogFileTail> _tails = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastResolve = DateTime.MinValue;
    private DateTime _lastScan = DateTime.MinValue;
    private string? _logsDir;
    private string? _lastError;
    private bool _wasOpen;

    public ArenaWatcher(SettingsStore settings, ArenaStore store, LiveState live, EventHub hub, ILogger<ArenaWatcher> log)
    {
        _settings = settings;
        _store = store;
        _live = live;
        _hub = hub;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Tick();
                _lastError = null;
            }
            catch (Exception ex)
            {
                if (_lastError != ex.Message)
                {
                    _lastError = ex.Message;
                    _log.LogWarning(ex, "Arena log reading failed");
                    _live.AddFeed("error", "Arena log reading problem: " + ex.Message);
                }
            }
            try
            {
                await Task.Delay(1500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Tick()
    {
        if (_logsDir == null || DateTime.UtcNow - _lastResolve > TimeSpan.FromSeconds(30))
        {
            _lastResolve = DateTime.UtcNow;
            var dir = ResolveLogsDir();
            if (dir != _logsDir)
            {
                _logsDir = dir;
                _store.LogsFolder = dir;
                if (dir != null) _live.AddFeed("logs", "Reading Arena logs from " + dir);
                _hub.Publish("arena");
            }
        }
        if (_logsDir == null) return;

        if (DateTime.UtcNow - _lastScan > TimeSpan.FromSeconds(10))
        {
            _lastScan = DateTime.UtcNow;
            Discover(_logsDir);
        }

        var events = new List<ArenaEvent>();
        foreach (var tail in _tails.Values)
        {
            foreach (var entry in tail.ReadNew())
            {
                if (ArenaParser.Parse(entry) is { } ev) events.Add(ev);
            }
        }

        var offsetsMoved = _tails.Values.Any(t => t.CommittedOffset != _store.Offset(t.Path));
        var stale = _store.CurrentSince() is { } since && DateTimeOffset.Now - since >= ArenaTracker.StaleMatch;
        if (events.Count > 0 || offsetsMoved || stale)
        {
            // The store's Changed event tells open pages (topic "arena").
            _store.Update(f =>
            {
                var changed = false;
                foreach (var ev in events.OrderBy(e => e.At))
                {
                    changed |= ArenaTracker.Apply(f, ev, (text, at) => _live.AddFeed("arena", text, at));
                }
                changed |= ArenaTracker.ExpireStale(f, DateTimeOffset.Now, (text, at) => _live.AddFeed("arena", text, at));
                foreach (var t in _tails.Values) f.Offsets[t.Path] = t.CommittedOffset;
                return changed;
            });
        }

        var open = IsOpen();
        if (open != _wasOpen)
        {
            _wasOpen = open;
            _hub.Publish("arena");
        }
    }

    private bool IsOpen() => _store.LastActivityAt is { } t && DateTimeOffset.Now - t < TimeSpan.FromMinutes(3);

    private void Discover(string logsDir)
    {
        var folders = Directory.EnumerateDirectories(logsDir)
            .Select(d => (Dir: d, Time: FolderTime(Path.GetFileName(d))))
            .Where(x => x.Time != null)
            .OrderBy(x => x.Time)
            .ToList();
        if (folders.Count == 0) return;

        foreach (var (dir, _) in folders)
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*lifecycle*.log"))
            {
                if (_tails.ContainsKey(file)) continue;
                var saved = _store.Offset(file);
                var info = new FileInfo(file);
                if (saved > 0 && saved >= info.Length && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6)) continue;
                _tails[file] = new LogFileTail(file, saved);
            }
        }
        foreach (var (path, tail) in _tails.ToList())
        {
            var info = new FileInfo(path);
            if (!info.Exists || (tail.CommittedOffset >= info.Length && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6)))
            {
                _tails.Remove(path);
            }
        }

        // Is Arena open? Only file times are looked at: the newest session's logs move every minute or so while it runs.
        var newest = new DirectoryInfo(folders[^1].Dir).EnumerateFiles("*.log")
            .Select(f => f.LastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();
        _store.LastActivityAt = newest == DateTime.MinValue ? null : new DateTimeOffset(newest, TimeSpan.Zero).ToLocalTime();
    }

    private string? ResolveLogsDir()
    {
        var candidates = new[] { _settings.Current.ArenaFolder, DefaultFolder };
        foreach (var folder in candidates)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var path = Path.Combine(folder, "Logs");
            if (Directory.Exists(path)) return path;
        }
        return null;
    }

    private static DateTime? FolderTime(string name)
    {
        var m = FolderRx().Match(name);
        if (!m.Success) return null;
        int G(string g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        try
        {
            return new DateTime(G("y"), G("mo"), G("d"), G("h"), G("mi"), G("s"));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
