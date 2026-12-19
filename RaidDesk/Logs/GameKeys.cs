using System.Text.Json.Nodes;

namespace RaidDesk.Logs;

/// <summary>
/// Reads which key Tarkov takes screenshots with, from the game's own Control.ini
/// (%AppData%\Battlestate Games\Escape from Tarkov\Settings). Read-only, opened shared, never written.
/// </summary>
public static class GameKeys
{
    private static readonly object Gate = new();
    private static DateTime _stamp;
    private static string[] _cached = [];

    public static string ControlFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Battlestate Games", "Escape from Tarkov", "Settings", "Control.ini");

    /// <summary>The screenshot key(s) as people say them, e.g. ["Insert"]. Empty if the file can't be read.</summary>
    public static string[] Screenshot()
    {
        var file = ControlFile;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(file);
            lock (Gate)
            {
                if (stamp == _stamp) return _cached;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                _cached = Parse(reader.ReadToEnd(), "MakeScreenshot");
                _stamp = stamp;
                return _cached;
            }
        }
        catch (Exception)
        {
            return []; // game not installed here, or the file is being written; the page falls back to "your screenshot key"
        }
    }

    public static string[] Parse(string json, string action)
    {
        if (JsonNode.Parse(json)?["keyBindings"] is not JsonArray bindings) return [];
        var binding = bindings.OfType<JsonObject>().FirstOrDefault(b => (string?)b["keyName"] == action);
        return (binding?["variants"] as JsonArray)?.OfType<JsonObject>()
            .Select(v => string.Join(" + ", (v["keyCode"] as JsonArray)?.Select(k => Friendly((string?)k)).Where(k => k.Length > 0) ?? []))
            .Where(k => k.Length > 0)
            .Distinct()
            .ToArray() ?? [];
    }

    /// <summary>Unity key names to what's printed on the keyboard.</summary>
    public static string Friendly(string? key) => key switch
    {
        null or "" or "None" => "",
        "SysReq" or "Print" => "Print Screen",
        "PageUp" => "Page Up",
        "PageDown" => "Page Down",
        "BackQuote" => "`",
        "LeftShift" => "Left Shift",
        "RightShift" => "Right Shift",
        "LeftControl" => "Left Ctrl",
        "RightControl" => "Right Ctrl",
        "LeftAlt" => "Left Alt",
        "RightAlt" => "Right Alt",
        "Mouse3" => "Mouse 4",
        "Mouse4" => "Mouse 5",
        _ when key.StartsWith("Alpha", StringComparison.Ordinal) => key[5..],
        _ when key.StartsWith("Keypad", StringComparison.Ordinal) => "Num " + key[6..],
        _ => key,
    };
}
