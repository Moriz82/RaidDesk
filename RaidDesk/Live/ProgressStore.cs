using System.Text.Json;

namespace RaidDesk.Live;

public sealed class TaskProgress
{
    /// <summary>active, completed or failed.</summary>
    public string Status { get; set; } = "active";
    /// <summary>
    /// log (read from game logs), manual (you set it), screenshot (seen on your Tasks tab) or sweep
    /// (worked out from a full set of Tasks screenshots: unlocked for you but not on the tab, so finished).
    /// </summary>
    public string Source { get; set; } = "manual";
    public DateTimeOffset At { get; set; }
}

public sealed class ModeProgress
{
    public int? Level { get; set; }
    /// <summary>USEC or BEAR.</summary>
    public string? Faction { get; set; }
    public Dictionary<string, TaskProgress> Tasks { get; set; } = new();
    /// <summary>Objective id to how many of it you have done (only for objectives you tick off).</summary>
    public Dictionary<string, int> Objectives { get; set; } = new();
    /// <summary>Objective id to the spots ("x,z") a screenshot there ticked off, so one spot only counts once.</summary>
    public Dictionary<string, List<string>> SpotsDone { get; set; } = new();
    /// <summary>Quest id to how far along it is, 0 to 100, as its bar on your Tasks tab showed it last.</summary>
    public Dictionary<string, int> Percent { get; set; } = new();
    /// <summary>Hideout station id to built level.</summary>
    public Dictionary<string, int> Hideout { get; set; } = new();
    /// <summary>Trader id to loyalty level.</summary>
    public Dictionary<string, int> TraderLevels { get; set; } = new();
    /// <summary>Locked items: item id to how many copies to keep no matter what RaidDesk would advise.</summary>
    public Dictionary<string, int> Keep { get; set; } = new();
    /// <summary>Items you want (for a build, a trade, anything): item id to how many.</summary>
    public Dictionary<string, int> Wishlist { get; set; } = new();
    public StoryProgress Story { get; set; } = new();
    /// <summary>When finished quests were last worked out from your Tasks screenshots (null: not done, or undone).</summary>
    public DateTimeOffset? SweepAt { get; set; }
    /// <summary>True once that has run by itself; after that it only runs when you ask.</summary>
    public bool SweepAuto { get; set; }
    /// <summary>Quests you reset after they were worked out as finished; working it out again leaves them alone.</summary>
    public List<string> SweepSkip { get; set; } = new();
}

public sealed class StoryProgress
{
    /// <summary>The ending you're going for: savior, fallen, debtor or survivor.</summary>
    public string? Ending { get; set; }
    /// <summary>Story chapter id to active or completed.</summary>
    public Dictionary<string, string> Chapters { get; set; } = new();
    /// <summary>Decision id to the option you picked.</summary>
    public Dictionary<string, string> Decisions { get; set; } = new();
}

public sealed class RaidRecord
{
    public string Mode { get; set; } = "pvp";
    public string? MapId { get; set; }
    public string? MapName { get; set; }
    public string? RaidId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

public sealed class ProgressFileModel
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ModeProgress> Modes { get; set; } = new();
    public List<RaidRecord> Raids { get; set; } = new();
}

/// <summary>Your progress, one section per mode (PvP, PvE, Seasonal), saved to data\progress.json after every change.</summary>
public sealed class ProgressStore
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private readonly ProgressFileModel _model;

    public ProgressStore(AppPaths paths)
    {
        _path = paths.ProgressFile;
        _model = JsonFile.Read<ProgressFileModel>(_path) ?? new ProgressFileModel();
        foreach (var mode in GameModes.All)
        {
            _model.Modes.TryAdd(mode, new ModeProgress());
        }
        Save();
    }

    public event Action? Changed;

    /// <summary>A private copy, safe to read while the store keeps changing.</summary>
    public ModeProgress Snapshot(string mode)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(Get(mode), JsonFile.Options);
            return JsonSerializer.Deserialize<ModeProgress>(json, JsonFile.Options)!;
        }
    }

    public RaidRecord[] Raids()
    {
        lock (_lock) return _model.Raids.ToArray();
    }

    public void SetTask(string mode, string taskId, string? status, string source, DateTimeOffset at)
    {
        Change(mode, p =>
        {
            if (status == null)
            {
                // Resetting a quest the sweep marked finished means "not finished": remember that.
                if (p.Tasks.GetValueOrDefault(taskId)?.Source == "sweep" && !p.SweepSkip.Contains(taskId)) p.SweepSkip.Add(taskId);
                p.Tasks.Remove(taskId);
            }
            else p.Tasks[taskId] = new TaskProgress { Status = status, Source = source, At = at };
        });
    }

    /// <summary>Replaces the quests marked finished by the last sweep with these. Quests with any other source are untouched.</summary>
    public void ReplaceSweep(string mode, IEnumerable<string> finished, DateTimeOffset at, bool auto)
    {
        Change(mode, p =>
        {
            foreach (var id in p.Tasks.Where(t => t.Value.Source == "sweep").Select(t => t.Key).ToList()) p.Tasks.Remove(id);
            foreach (var id in finished)
            {
                if (p.Tasks.ContainsKey(id) || p.SweepSkip.Contains(id)) continue;
                p.Tasks[id] = new TaskProgress { Status = "completed", Source = "sweep", At = at };
            }
            p.SweepAt = at;
            if (auto) p.SweepAuto = true;
        });
    }

    public void UndoSweep(string mode) =>
        Change(mode, p =>
        {
            foreach (var id in p.Tasks.Where(t => t.Value.Source == "sweep").Select(t => t.Key).ToList()) p.Tasks.Remove(id);
            p.SweepAt = null;
            p.SweepAuto = true;
        });

    public void SetObjective(string mode, string objectiveId, int done) =>
        Change(mode, p =>
        {
            if (done <= 0) p.Objectives.Remove(objectiveId);
            else p.Objectives[objectiveId] = done;
        });

    /// <summary>
    /// A screenshot at an objective's spot: sets its count and remembers the spot. With <paramref name="spot"/> null,
    /// <paramref name="done"/> is set and <paramref name="forgetSpot"/> (if given) is forgotten (undo).
    /// </summary>
    public void SetObjectiveAtSpot(string mode, string objectiveId, int done, string? spot, string? forgetSpot = null) =>
        Change(mode, p =>
        {
            if (done <= 0) p.Objectives.Remove(objectiveId);
            else p.Objectives[objectiveId] = done;
            if (!p.SpotsDone.TryGetValue(objectiveId, out var list)) p.SpotsDone[objectiveId] = list = [];
            if (spot != null && !list.Contains(spot)) list.Add(spot);
            if (forgetSpot != null) list.Remove(forgetSpot);
            if (list.Count == 0) p.SpotsDone.Remove(objectiveId);
        });

    /// <summary>A quest's progress bar as last seen, 0 to 100; null forgets it.</summary>
    public void SetPercent(string mode, string taskId, int? percent) =>
        Change(mode, p =>
        {
            if (percent is null) p.Percent.Remove(taskId);
            else p.Percent[taskId] = Math.Clamp(percent.Value, 0, 100);
        });

    public void SetLevel(string mode, int? level) => Change(mode, p => p.Level = level is > 0 and <= 100 ? level : null);

    public void SetFaction(string mode, string? faction) =>
        Change(mode, p => p.Faction = faction is "USEC" or "BEAR" ? faction : null);

    public void SetHideout(string mode, string stationId, int level) =>
        Change(mode, p =>
        {
            if (level <= 0) p.Hideout.Remove(stationId);
            else p.Hideout[stationId] = level;
        });

    public void SetTraderLevel(string mode, string traderId, int level) =>
        Change(mode, p =>
        {
            if (level <= 0) p.TraderLevels.Remove(traderId);
            else p.TraderLevels[traderId] = level;
        });

    /// <summary>Lock an item: keep this many copies (0 unlocks it).</summary>
    public void SetKeep(string mode, string itemId, int count) =>
        Change(mode, p =>
        {
            if (count <= 0) p.Keep.Remove(itemId);
            else p.Keep[itemId] = Math.Min(count, 999_999);
        });

    /// <summary>Put an item on your wishlist: want this many (0 takes it off).</summary>
    public void SetWish(string mode, string itemId, int count) =>
        Change(mode, p =>
        {
            if (count <= 0) p.Wishlist.Remove(itemId);
            else p.Wishlist[itemId] = Math.Min(count, 999_999);
        });

    public void SetEnding(string mode, string? ending) =>
        Change(mode, p => p.Story.Ending = ending is "savior" or "fallen" or "debtor" or "survivor" ? ending : null);

    public void SetChapter(string mode, string chapterId, string? status) =>
        Change(mode, p =>
        {
            if (status is "active" or "completed") p.Story.Chapters[chapterId] = status;
            else p.Story.Chapters.Remove(chapterId);
        });

    public void SetDecision(string mode, string decisionId, string? optionId) =>
        Change(mode, p =>
        {
            if (string.IsNullOrEmpty(optionId)) p.Story.Decisions.Remove(decisionId);
            else p.Story.Decisions[decisionId] = optionId;
        });

    public void AddRaid(RaidRecord raid)
    {
        lock (_lock)
        {
            if (raid.RaidId != null && _model.Raids.Any(r => r.RaidId == raid.RaidId && r.Mode == raid.Mode)) return;
            _model.Raids.Add(raid);
            if (_model.Raids.Count > 1000) _model.Raids.RemoveRange(0, _model.Raids.Count - 1000);
            Save();
        }
        Changed?.Invoke();
    }

    private void Change(string mode, Action<ModeProgress> change)
    {
        lock (_lock)
        {
            change(Get(mode));
            Save();
        }
        Changed?.Invoke();
    }

    private ModeProgress Get(string mode)
    {
        mode = GameModes.Normalize(mode);
        if (!_model.Modes.TryGetValue(mode, out var p))
        {
            _model.Modes[mode] = p = new ModeProgress();
        }
        return p;
    }

    private void Save() => JsonFile.Write(_path, _model);
}
