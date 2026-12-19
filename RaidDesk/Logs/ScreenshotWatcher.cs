using System.Globalization;
using System.Text.RegularExpressions;
using RaidDesk.Live;

namespace RaidDesk.Logs;

/// <summary>
/// Watches the game's screenshot folder. In a raid, Tarkov writes your position and facing into each
/// screenshot's file name, and only the name is used. In menus, a screenshot is read as a stash scan.
/// Screenshots are never moved, changed or deleted.
/// </summary>
public sealed partial class ScreenshotWatcher : BackgroundService
{
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    // e.g. "2026-12-18[13-05]_123.45, 6.78, -90.12_0.01234, 0.98765, -0.01234, 0.12345_12.34 (0).png"
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}\[\d{2}-\d{2}\]_?(?<x>-?\d+(?:\.\d+)?), (?<y>-?\d+(?:\.\d+)?), (?<z>-?\d+(?:\.\d+)?)_(?<qx>-?\d+(?:\.\d+)?), (?<qy>-?\d+(?:\.\d+)?), (?<qz>-?\d+(?:\.\d+)?), (?<qw>-?\d+(?:\.\d+)?)")]
    private static partial Regex NameRx();

    private readonly SettingsStore _settings;
    private readonly LiveState _live;
    private readonly EventHub _hub;
    private readonly Stash.StashScanner _stash;
    private readonly ILogger<ScreenshotWatcher> _log;
    private readonly GameData.GameDataService _data;
    private readonly ProgressStore _progress;
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private string? _folder;
    private DateTime _folderStamp;

    public ScreenshotWatcher(SettingsStore settings, LiveState live, EventHub hub, Stash.StashScanner stash, GameData.GameDataService data, ProgressStore progress, ILogger<ScreenshotWatcher> log)
    {
        _settings = settings;
        _live = live;
        _hub = hub;
        _stash = stash;
        _data = data;
        _progress = progress;
        _log = log;
    }

    /// <summary>A screenshot standing on an objective's spot ticks that objective off (see <see cref="Planning.SpotCheck"/>).</summary>
    private void TickSpot(PlayerPosition pos)
    {
        try
        {
            if (_data.Current is not { } d) return;
            var mode = _live.Mode;
            var result = Planning.SpotCheck.Check(d, _progress.Snapshot(mode), pos);
            if (result == null) return;
            foreach (var hit in result.Done)
            {
                _progress.SetObjectiveAtSpot(mode, hit.ObjectiveId, hit.After, hit.Spot);
                _live.AddFeed("spot", $"Done from your screenshot: {hit.Text} ({hit.Task})");
            }
            _live.LastSpot = result;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Checking the screenshot against objective spots failed");
        }
    }

    public static bool TryParse(string fileName, out double x, out double y, out double z, out double yawDegrees)
    {
        x = y = z = yawDegrees = 0;
        var m = NameRx().Match(fileName);
        if (!m.Success) return false;
        double G(string g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        x = G("x");
        y = G("y");
        z = G("z");
        double qx = G("qx"), qy = G("qy"), qz = G("qz"), qw = G("qw");
        // Rotation about the vertical (Y) axis. Approximate until checked against a real screenshot.
        var yaw = Math.Atan2(2 * (qw * qy + qx * qz), 1 - 2 * (qx * qx + qy * qy));
        yawDegrees = yaw * 180 / Math.PI;
        return true;
    }

    public static string DefaultFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Escape from Tarkov", "Screenshots");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Screenshot folder check failed");
            }

            try
            {
                await Task.Delay(750, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Tick()
    {
        var folder = _settings.Current.ScreenshotsFolder is { Length: > 0 } f ? f : DefaultFolder();
        if (!Directory.Exists(folder))
        {
            if (_live.ScreenshotsFolder != null)
            {
                _live.ScreenshotsFolder = null;
                _hub.Publish("state");
            }
            return;
        }

        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
        {
            // New folder: ignore what was there before RaidDesk started, react to everything newer.
            // (The game creates the folder with your first screenshot, which should count.)
            _folder = folder;
            _seen.Clear();
            foreach (var file in Directory.EnumerateFiles(folder, "*.png"))
            {
                if (File.GetLastWriteTimeUtc(file) < _startedUtc) _seen.Add(Path.GetFileName(file));
            }
            _folderStamp = DateTime.MinValue;
            _live.ScreenshotsFolder = folder;
            _hub.Publish("state");
        }

        var stamp = Directory.GetLastWriteTimeUtc(folder);
        if (stamp == _folderStamp) return;
        _folderStamp = stamp;

        var fresh = Directory.EnumerateFiles(folder, "*.png")
            .Where(f => _seen.Add(Path.GetFileName(f)))
            .OrderBy(File.GetLastWriteTimeUtc)
            .ToList();
        if (fresh.Count == 0) return;

        var raid = _live.Raid;
        var inRaid = raid.Phase is RaidPhase.InRaid or RaidPhase.Loading or RaidPhase.Matching;
        if (inRaid)
        {
            // Each shot moves you on the map, and a shot taken standing on an objective ticks it off.
            var moved = false;
            foreach (var file in fresh)
            {
                if (!TryParse(Path.GetFileName(file), out var x, out var y, out var z, out var yaw)) continue;
                var pos = new PlayerPosition(raid.MapId, x, y, z, yaw, DateTimeOffset.Now);
                _live.SetPosition(pos);
                moved = true;
                TickSpot(pos);
            }
            if (moved) _hub.Publish("position");
            return;
        }

        foreach (var file in fresh) _stash.Enqueue(file);
    }
}
