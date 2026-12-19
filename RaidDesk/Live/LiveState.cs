using System.Collections.Concurrent;
using System.Threading.Channels;

namespace RaidDesk.Live;

public enum RaidPhase { Idle, Loading, Matching, InRaid, Ended }

public sealed record RaidInfo(
    RaidPhase Phase,
    string? MapId,
    string? MapName,
    string? RaidId,
    DateTimeOffset? LoadingAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt);

public sealed record PlayerPosition(string? MapId, double X, double Y, double Z, double Yaw, DateTimeOffset At);

public sealed record FeedEntry(DateTimeOffset At, string Kind, string Text);

/// <summary>What is happening right now: mode, raid, last known position, and a short activity feed.</summary>
public sealed class LiveState
{
    private readonly Lock _lock = new();
    private readonly LinkedList<FeedEntry> _feed = new();
    private RaidInfo _raid = new(RaidPhase.Idle, null, null, null, null, null, null);

    public LiveState(SettingsStore settings)
    {
        Mode = GameModes.Normalize(settings.Current.DefaultMode);
    }

    public event Action<string>? ModeChanged;

    public string Mode { get; private set; }
    public string ModeSource { get; private set; } = "default";
    public RaidInfo Raid { get { lock (_lock) return _raid; } }
    public PlayerPosition? Position { get; private set; }
    public string? GameFolder { get; set; }
    public string? LogsFolder { get; set; }
    public string? ScreenshotsFolder { get; set; }
    public string? GameVersion { get; set; }
    public DateTimeOffset? LastLogEventAt { get; set; }

    public void SetMode(string mode, string source)
    {
        mode = GameModes.Normalize(mode);
        bool changed;
        lock (_lock)
        {
            changed = Mode != mode;
            Mode = mode;
            ModeSource = source;
        }
        if (changed) ModeChanged?.Invoke(mode);
    }

    public void SetRaid(RaidInfo raid)
    {
        lock (_lock) _raid = raid;
    }

    /// <summary>Where you were at your first screenshot of the current raid: close to where you spawned.</summary>
    public PlayerPosition? Spawn { get; private set; }

    /// <summary>What the last in-raid screenshot ticked off at an objective spot, or the objectives it could be (to ask).</summary>
    public Planning.SpotResult? LastSpot { get; set; }

    private readonly List<ItemCheckResult> _itemChecks = new();

    /// <summary>The last item checks (Shift + click in game), newest first.</summary>
    public ItemCheckResult[] ItemChecks { get { lock (_itemChecks) return [.. _itemChecks]; } }

    public void AddItemCheck(ItemCheckResult r)
    {
        lock (_itemChecks)
        {
            _itemChecks.Insert(0, r);
            if (_itemChecks.Count > 30) _itemChecks.RemoveAt(_itemChecks.Count - 1);
        }
    }

    /// <summary>The first screenshot of a raid counts as your spawn if it's taken in its first 15 minutes.</summary>
    public static readonly TimeSpan SpawnWindow = TimeSpan.FromMinutes(15);

    public void SetPosition(PlayerPosition position)
    {
        lock (_lock)
        {
            Position = position;
            // A raid begins when it starts loading (shots during the deploy countdown count); the window runs from the start.
            var since = _raid.LoadingAt ?? _raid.StartedAt;
            var start = _raid.StartedAt ?? _raid.LoadingAt;
            var fresh = Spawn == null || Spawn.At < since || Spawn.MapId != position.MapId;
            if (fresh && since != null && position.MapId == _raid.MapId && position.At >= since && position.At - start <= SpawnWindow)
                Spawn = position;
        }
    }

    public void AddFeed(string kind, string text, DateTimeOffset? at = null)
    {
        lock (_lock)
        {
            _feed.AddFirst(new FeedEntry(at ?? DateTimeOffset.Now, kind, text));
            while (_feed.Count > 300) _feed.RemoveLast();
        }
    }

    public FeedEntry[] Feed()
    {
        lock (_lock) return _feed.ToArray();
    }
}

/// <summary>
/// Tells open browser pages that something changed (server-sent events).
/// Messages are just a topic name; the page then fetches what it needs.
/// </summary>
public sealed class EventHub
{
    private readonly ConcurrentDictionary<int, Channel<string>> _subscribers = new();
    private int _nextId;

    public (int Id, ChannelReader<string> Reader) Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        var id = Interlocked.Increment(ref _nextId);
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(int id)
    {
        if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
    }

    public void Publish(string topic)
    {
        foreach (var channel in _subscribers.Values) channel.Writer.TryWrite(topic);
    }
}
