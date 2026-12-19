using System.Text.Json;
using System.Text.Json.Serialization;

namespace RaidDesk;

/// <summary>Where RaidDesk keeps its own files. Never inside the game folder.</summary>
public sealed class AppPaths
{
    public required string DataDir { get; init; }
    public string CacheDir => Path.Combine(DataDir, "cache");
    public string ProgressFile => Path.Combine(DataDir, "progress.json");
    public string SettingsFile => Path.Combine(DataDir, "settings.json");
    public string LogStateFile => Path.Combine(DataDir, "logstate.json");

    public static AppPaths Resolve(string[] args)
    {
        string? dir = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--data") dir = args[i + 1];
        }
        dir ??= Environment.GetEnvironmentVariable("RAIDDESK_DATA");
        dir ??= FindDataNextToSolution();
        dir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaidDesk");
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(dir);
        return new AppPaths { DataDir = dir };
    }

    // app\RaidDesk.slnx lives in ...\TarkovTracker\app, so data goes to ...\TarkovTracker\data.
    private static string? FindDataNextToSolution()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null)
        {
            if (d.GetFiles("RaidDesk.sln*").Length > 0)
            {
                return Path.Combine(d.Parent?.FullName ?? d.FullName, "data");
            }
            d = d.Parent;
        }
        return null;
    }
}

public static class GameModes
{
    public static readonly string[] All = ["pvp", "pve", "seasonal"];

    /// <summary>json.tarkov.dev path segment for a mode.</summary>
    public static string Segment(string mode) => mode switch
    {
        "pve" => "pve",
        "seasonal" => "pvp-season",
        _ => "regular",
    };

    /// <summary>Maps the game's "Session mode:" log value to our mode key.</summary>
    public static string? FromLog(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "regular" or "pvp" => "pvp",
        "pve" => "pve",
        "pvpseason" or "seasonal" or "szn" => "seasonal",
        _ => null,
    };

    public static string Normalize(string? mode) => mode is "pve" or "seasonal" ? mode : "pvp";

    public static string Label(string mode) => mode switch
    {
        "pve" => "PvE",
        "seasonal" => "Seasonal",
        _ => "PvP",
    };
}

public sealed class MapViewSettings
{
    public double RotationOffset { get; set; }
    public bool FlipX { get; set; }
}

public sealed class Settings
{
    public string DefaultMode { get; set; } = "pvp";
    /// <summary>Optional override; otherwise found from the registry or the default BSG path.</summary>
    public string? GameFolder { get; set; }
    /// <summary>Optional override; otherwise Documents\Escape from Tarkov\Screenshots.</summary>
    public string? ScreenshotsFolder { get; set; }
    /// <summary>Optional override; otherwise C:\Battlestate Games\Escape from Tarkov Arena.</summary>
    public string? ArenaFolder { get; set; }
    public bool AutoSwitchViews { get; set; } = true;
    public bool OpenBrowserOnStart { get; set; } = true;
    public double HeadingOffset { get; set; }
    /// <summary>Shift + left click on an item in game shows its value and what needs it here (reads a small screen area around the mouse).</summary>
    public bool ItemCheck { get; set; } = true;
    public Dictionary<string, MapViewSettings> MapViews { get; set; } = new();
}

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private Settings _current;

    public SettingsStore(AppPaths paths)
    {
        _path = paths.SettingsFile;
        _current = JsonFile.Read<Settings>(_path) ?? new Settings();
        JsonFile.Write(_path, _current);
    }

    public Settings Current
    {
        get { lock (_lock) { return _current; } }
    }

    public void Update(Action<Settings> change)
    {
        lock (_lock)
        {
            change(_current);
            JsonFile.Write(_path, _current);
        }
    }
}

public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static T? Read<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<T>(stream, Options);
        }
        catch (JsonException)
        {
            // Keep the broken file for inspection instead of silently losing it.
            File.Copy(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            return default;
        }
    }

    /// <summary>Writes to a temp file, then swaps it in, so a crash never leaves half a file.</summary>
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
