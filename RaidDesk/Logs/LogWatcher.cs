using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RaidDesk.GameData;
using RaidDesk.Live;

namespace RaidDesk.Logs;

/// <summary>
/// Reads the game's log files (read-only) and turns them into progress and raid updates.
/// It never touches the game process: no memory reading, no input, no window access.
/// </summary>
public sealed partial class LogWatcher : BackgroundService
{
    private const string DefaultGameFolder = @"C:\Battlestate Games\Escape from Tarkov";
    private static readonly TimeSpan FullScanEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleRaid = TimeSpan.FromMinutes(75);

    [GeneratedRegex(@"^log_(?<y>\d{4})\.(?<mo>\d{2})\.(?<d>\d{2})_(?<h>\d{1,2})-(?<mi>\d{2})-(?<s>\d{2})")]
    private static partial Regex FolderRx();

    private readonly SettingsStore _settings;
    private readonly AppPaths _paths;
    private readonly LiveState _live;
    private readonly ProgressStore _progress;
    private readonly GameDataService _data;
    private readonly EventHub _hub;
    private readonly ILogger<LogWatcher> _log;

    private readonly Dictionary<string, LogFileTail> _tails = new(StringComparer.OrdinalIgnoreCase);
    private LogState _state = new();
    private DateTime _lastFullScan = DateTime.MinValue;
    private DateTime _lastSave = DateTime.MinValue;
    private DateTime _lastResolve = DateTime.MinValue;
    private string? _logsDir;
    private string? _lastError;

    public LogWatcher(SettingsStore settings, AppPaths paths, LiveState live, ProgressStore progress,
        GameDataService data, EventHub hub, ILogger<LogWatcher> log)
    {
        _settings = settings;
        _paths = paths;
        _live = live;
        _progress = progress;
        _data = data;
        _hub = hub;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _state = JsonFile.Read<LogState>(_paths.LogStateFile) ?? new LogState();
        if (_state.Mode != null) _live.SetMode(_state.Mode, "log");
        if (_state.Raid != null) _live.SetRaid(_state.Raid);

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
                    _log.LogWarning(ex, "Log reading failed");
                    _live.AddFeed("error", "Log reading problem: " + ex.Message);
                    _hub.Publish("state");
                }
            }

            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        SaveState();
    }

    private void Tick()
    {
        if (_logsDir == null || DateTime.UtcNow - _lastResolve > TimeSpan.FromSeconds(30))
        {
            _lastResolve = DateTime.UtcNow;
            var resolved = ResolveLogsDir();
            if (resolved != _logsDir)
            {
                _logsDir = resolved;
                _live.LogsFolder = resolved;
                if (resolved != null) _live.AddFeed("logs", "Reading game logs from " + resolved);
                _hub.Publish("state");
            }
        }
        if (_logsDir == null) return;

        // Wait for game data so map and task names resolve. Nothing is skipped: files aren't read until then.
        if (_data.Current == null) return;

        if (DateTime.UtcNow - _lastFullScan > FullScanEvery)
        {
            _lastFullScan = DateTime.UtcNow;
            DiscoverFiles(_logsDir);
        }

        var events = new List<LogEvent>();
        foreach (var tail in _tails.Values)
        {
            foreach (var entry in tail.ReadNew())
            {
                events.AddRange(LogParser.Parse(entry));
            }
        }

        var changed = false;
        foreach (var ev in events.OrderBy(e => e.At))
        {
            changed |= Apply(ev);
        }

        ExpireStaleRaid();

        if (changed || DateTime.UtcNow - _lastSave > TimeSpan.FromSeconds(10))
        {
            SaveState();
        }
        if (changed) _hub.Publish("state");
    }

    private void DiscoverFiles(string logsDir)
    {
        var folders = Directory.EnumerateDirectories(logsDir)
            .Select(d => (Dir: d, Time: FolderTime(System.IO.Path.GetFileName(d))))
            .Where(f => f.Time != null)
            .OrderBy(f => f.Time)
            .ToList();

        foreach (var (dir, _) in folders)
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
            {
                if (_tails.ContainsKey(file) || !IsWanted(file)) continue;

                var saved = _state.Offsets.GetValueOrDefault(file, 0);
                var info = new FileInfo(file);
                // Fully read and long finished: nothing left to follow.
                if (saved > 0 && saved >= info.Length && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6)) continue;

                _tails[file] = new LogFileTail(file, saved);
            }
        }

        // Stop following files from old sessions once they're fully read.
        foreach (var (path, tail) in _tails.ToList())
        {
            var info = new FileInfo(path);
            if (!info.Exists || (tail.CommittedOffset >= info.Length && info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-6)))
            {
                _state.Offsets[path] = tail.CommittedOffset;
                _tails.Remove(path);
            }
        }
    }

    private static bool IsWanted(string file)
    {
        var name = System.IO.Path.GetFileName(file);
        return name.Contains("application", StringComparison.OrdinalIgnoreCase)
            || name.Contains("notifications", StringComparison.OrdinalIgnoreCase)
            || name.Contains("backend", StringComparison.OrdinalIgnoreCase);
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

    // ---------- applying events ----------

    private bool Apply(LogEvent ev)
    {
        _live.LastLogEventAt = ev.At;
        var data = _data.Current!;
        var raid = _live.Raid;

        switch (ev)
        {
            case SessionModeEvent s when s.Mode != null:
                if (s.Mode != _live.Mode) _live.AddFeed("mode", $"Game mode: {GameModes.Label(s.Mode)}", s.At);
                _live.SetMode(s.Mode, "log");
                _state.Mode = s.Mode;
                return true;

            case SessionModeEvent s:
                _live.AddFeed("error", $"Unknown game mode in log: '{s.Raw}'", s.At);
                return true;

            case MapLoadingEvent m:
            {
                var map = data.MapByScenePath(m.ScenePath);
                SetRaid(new RaidInfo(RaidPhase.Loading, map?.Id, map?.Name, null, m.At, null, null));
                _live.AddFeed("raid", $"Loading {map?.Name ?? m.ScenePath}", m.At);
                return true;
            }

            case MatchFoundEvent mf:
            {
                var map = data.MapByNameId(mf.LocationId);
                var reconnect = mf.RaidId != null && raid.RaidId == mf.RaidId;
                SetRaid(raid with
                {
                    Phase = reconnect && raid.StartedAt != null ? RaidPhase.InRaid : RaidPhase.Matching,
                    MapId = map?.Id ?? raid.MapId,
                    MapName = map?.Name ?? raid.MapName ?? mf.LocationId,
                    RaidId = mf.RaidId,
                    LoadingAt = raid.LoadingAt ?? mf.At,
                });
                _live.AddFeed("raid", reconnect ? $"Reconnected to {map?.Name}" : $"Match found: {map?.Name ?? mf.LocationId}", mf.At);
                return true;
            }

            case RaidStartedEvent rs:
                if (raid.Phase is RaidPhase.Loading or RaidPhase.Matching)
                {
                    SetRaid(raid with { Phase = RaidPhase.InRaid, StartedAt = rs.At, EndedAt = null });
                    _live.AddFeed("raid", $"Raid started on {raid.MapName ?? "unknown map"}", rs.At);
                    return true;
                }
                return false;

            case MatchingAbortedEvent ma:
                SetRaid(new RaidInfo(RaidPhase.Idle, null, null, null, null, null, null));
                _live.AddFeed("raid", "Matching cancelled", ma.At);
                return true;

            case RaidExitedEvent rx:
                return EndRaid(rx.At, "Raid over");

            case ProfileSelectedEvent ps:
                return raid.Phase == RaidPhase.InRaid && EndRaid(ps.At, "Back from raid");

            case MenuReachedEvent mr:
                if (mr.GameVersion.Length > 0) _live.GameVersion = mr.GameVersion;
                if (raid.Phase == RaidPhase.InRaid) return EndRaid(mr.At, "Back in menus");
                return false;

            case TaskChangedEvent t:
            {
                var status = t.Change switch
                {
                    TaskChange.Started => "active",
                    TaskChange.Failed => "failed",
                    _ => "completed",
                };
                var mode = _live.Mode;
                _progress.SetTask(mode, t.TaskId, status, "log", t.At);
                var name = data.Tasks.TryGetValue(t.TaskId, out var task) ? task.Name : t.TaskId;
                var verb = t.Change switch
                {
                    TaskChange.Started => "Started",
                    TaskChange.Failed => "Failed",
                    _ => "Completed",
                };
                _live.AddFeed("task", $"{verb}: {name} ({GameModes.Label(mode)})", t.At);
                if (t.Items.Length > 0)
                {
                    var from = data.TraderName(t.TraderId);
                    var what = string.Join(", ", t.Items.Select(i => DescribeStack(data, i)));
                    _live.AddFeed("reward", t.Change == TaskChange.Completed
                        ? $"Reward waiting in {from}'s messages: {what}. Collect it within 48 hours."
                        : $"{from} sent {what} for {name}. Collect it from the messages.", t.At);
                }
                _hub.Publish("progress");
                return true;
            }

            case FleaSoldEvent f:
                _live.AddFeed("flea", $"Flea sale: {(f.ItemId != null ? data.ItemName(f.ItemId) : "item")} x{f.Count}", f.At);
                return true;
        }
        return false;
    }

    internal static string DescribeStack(GameDataSnapshot data, ItemStack stack) => stack.ItemId switch
    {
        "5449016a4bdc2d6f028b456f" => $"{stack.Count:N0} ₽",
        "5696686a4bdc2da3298b456a" => $"${stack.Count:N0}",
        "569668774bdc2da2298b4568" => $"€{stack.Count:N0}",
        _ => stack.Count > 1 ? $"{stack.Count}× {data.ItemName(stack.ItemId)}" : data.ItemName(stack.ItemId),
    };

    private bool EndRaid(DateTimeOffset at, string text)
    {
        var raid = _live.Raid;
        if (raid.Phase is RaidPhase.Idle or RaidPhase.Ended) return false;
        // A line from before this raid loaded (an older log read late) can't end it.
        if (raid.LoadingAt is { } loading && at < loading) return false;
        if (raid.StartedAt != null)
        {
            _progress.AddRaid(new RaidRecord
            {
                Mode = _live.Mode,
                MapId = raid.MapId,
                MapName = raid.MapName,
                RaidId = raid.RaidId,
                StartedAt = raid.StartedAt,
                EndedAt = at,
            });
        }
        SetRaid(raid with { Phase = RaidPhase.Ended, EndedAt = at });
        _live.AddFeed("raid", $"{text}: {raid.MapName ?? "unknown map"}", at);
        return true;
    }

    private void ExpireStaleRaid()
    {
        var raid = _live.Raid;
        var since = raid.StartedAt ?? raid.LoadingAt;
        if (raid.Phase is RaidPhase.Loading or RaidPhase.Matching or RaidPhase.InRaid
            && since != null && DateTimeOffset.Now - since > StaleRaid)
        {
            SetRaid(raid with { Phase = RaidPhase.Ended, EndedAt = DateTimeOffset.Now });
            _hub.Publish("state");
        }
    }

    private void SetRaid(RaidInfo raid)
    {
        _live.SetRaid(raid);
        _state.Raid = raid;
        _hub.Publish("raid");
    }

    // ---------- finding the logs ----------

    private string? ResolveLogsDir()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_settings.Current.GameFolder)) candidates.Add(_settings.Current.GameFolder);
        candidates.AddRange(RegistryInstallLocations());
        candidates.Add(DefaultGameFolder);

        foreach (var folder in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(folder)) _live.GameFolder ??= folder;
            foreach (var sub in new[] { "Logs", @"build\Logs" })
            {
                var path = System.IO.Path.Combine(folder, sub);
                if (Directory.Exists(path)) return path;
            }
        }
        return null;
    }

    private static IEnumerable<string> RegistryInstallLocations()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EscapeFromTarkov";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                string? value = null;
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var sub = root.OpenSubKey(key);
                    value = sub?.GetValue("InstallLocation") as string;
                }
                catch (Exception)
                {
                    // Unreadable key: skip it.
                }
                if (!string.IsNullOrWhiteSpace(value)) yield return value.TrimEnd('\\');
            }
        }
    }

    private void SaveState()
    {
        foreach (var tail in _tails.Values)
        {
            _state.Offsets[tail.Path] = tail.CommittedOffset;
        }
        JsonFile.Write(_paths.LogStateFile, _state);
        _lastSave = DateTime.UtcNow;
    }

    private sealed class LogState
    {
        public Dictionary<string, long> Offsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Mode { get; set; }
        public RaidInfo? Raid { get; set; }
    }
}
