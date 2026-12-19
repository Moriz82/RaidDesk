namespace RaidDesk.Live;

public enum ArenaPhase { Menu, Matching, Loading, InMatch }

/// <summary>One Arena match, as Arena's lifecycle log tells it, plus what you marked by hand.</summary>
public sealed class ArenaMatch
{
    public string Id { get; set; } = "";
    /// <summary>The game's map id, e.g. "Arena_Bowl".</summary>
    public string Map { get; set; } = "";
    /// <summary>The game's mode id, e.g. "CheckPoint".</summary>
    public string Mode { get; set; } = "";
    public DateTimeOffset FoundAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int Deaths { get; set; }
    /// <summary>The game logged the match's end. False: you left early, or the game closed.</summary>
    public bool Finished { get; set; }
    /// <summary>"win" or "loss", as you marked it. Arena's logs don't say.</summary>
    public string? Result { get; set; }
    public int? Kills { get; set; }

    public ArenaMatch Copy() => (ArenaMatch)MemberwiseClone();
}

public sealed class ArenaFile
{
    public ArenaPhase Phase { get; set; }
    public ArenaMatch? Current { get; set; }
    public List<ArenaMatch> Matches { get; set; } = new();
    public Dictionary<string, long> Offsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ArenaSnapshot(ArenaPhase Phase, ArenaMatch? Current, ArenaMatch[] Matches, string? LogsFolder, DateTimeOffset? LastActivityAt);

/// <summary>Arena matches read from Arena's own logs. Kept in data\arena.json, apart from EFT progress.</summary>
public sealed class ArenaStore
{
    private const int Keep = 500;
    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly ArenaFile _file;

    public ArenaStore(AppPaths paths)
    {
        _path = Path.Combine(paths.DataDir, "arena.json");
        _file = JsonFile.Read<ArenaFile>(_path) ?? new ArenaFile();
    }

    public event Action? Changed;

    public string? LogsFolder { get; set; }

    /// <summary>When Arena last wrote any log file. Arena writes every minute or so while it's open.</summary>
    public DateTimeOffset? LastActivityAt { get; set; }

    public ArenaSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new ArenaSnapshot(_file.Phase, _file.Current?.Copy(), _file.Matches.Select(m => m.Copy()).ToArray(), LogsFolder, LastActivityAt);
        }
    }

    /// <summary>When the match in progress started (or was found), if there is one.</summary>
    public DateTimeOffset? CurrentSince()
    {
        lock (_lock) return _file.Current is { } c ? c.StartedAt ?? c.FoundAt : null;
    }

    public long Offset(string path)
    {
        lock (_lock) return _file.Offsets.GetValueOrDefault(path);
    }

    /// <summary>For the log reader: change the file under the lock and save it. Tell pages only when <paramref name="change"/> says something they show changed.</summary>
    public void Update(Func<ArenaFile, bool> change)
    {
        bool changed;
        lock (_lock)
        {
            changed = change(_file);
            if (_file.Matches.Count > Keep) _file.Matches.RemoveRange(0, _file.Matches.Count - Keep);
            JsonFile.Write(_path, _file);
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Your own note on a match: won or lost, and kills. Null leaves that part as it is; "" clears it.</summary>
    public bool Mark(string id, string? result, int? kills)
    {
        lock (_lock)
        {
            var m = _file.Matches.FirstOrDefault(x => x.Id == id) ?? (_file.Current?.Id == id ? _file.Current : null);
            if (m == null) return false;
            if (result != null) m.Result = result is "win" or "loss" ? result : null;
            if (kills != null) m.Kills = kills < 0 ? null : Math.Min(kills.Value, 999);
            JsonFile.Write(_path, _file);
        }
        Changed?.Invoke();
        return true;
    }
}
