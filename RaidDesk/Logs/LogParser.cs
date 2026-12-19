using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RaidDesk.Logs;

/// <summary>One log entry: the header line, plus the JSON block that follows it, if any.</summary>
public sealed record LogEntry(DateTimeOffset At, string Message, string? Json);

public abstract record LogEvent(DateTimeOffset At);
public sealed record SessionModeEvent(DateTimeOffset At, string? Mode, string Raw) : LogEvent(At);
public sealed record ProfileSelectedEvent(DateTimeOffset At) : LogEvent(At);
public sealed record MapLoadingEvent(DateTimeOffset At, string ScenePath) : LogEvent(At);
public sealed record MatchFoundEvent(DateTimeOffset At, string LocationId, string? RaidId, bool Online) : LogEvent(At);
public sealed record RaidStartedEvent(DateTimeOffset At) : LogEvent(At);
public sealed record MatchingAbortedEvent(DateTimeOffset At) : LogEvent(At);
public sealed record RaidExitedEvent(DateTimeOffset At, string? Location, string? RaidId) : LogEvent(At);
public sealed record MenuReachedEvent(DateTimeOffset At, string GameVersion) : LogEvent(At);
public enum TaskChange { Started, Failed, Completed }
public sealed record ItemStack(string ItemId, int Count);
/// <summary>A quest started, failed or finished. Items are what the trader sent with the message (rewards to collect).</summary>
public sealed record TaskChangedEvent(DateTimeOffset At, string TaskId, TaskChange Change, string? TraderId, ItemStack[] Items) : LogEvent(At)
{
    public TaskChangedEvent(DateTimeOffset at, string taskId, TaskChange change, string? traderId)
        : this(at, taskId, change, traderId, []) { }
}
public sealed record FleaSoldEvent(DateTimeOffset At, string? ItemId, int Count) : LogEvent(At);

/// <summary>
/// Recognises the EFT log lines that matter. The markers were cross-checked against
/// TarkovMonitor, TarkovHelper, RatScanner and TarkovTracker, which all agree on them.
/// </summary>
public static partial class LogParser
{
    // e.g. "2026-12-18 13:00:00.123 -06:00|1.3.5.1.49322|Info|application|scene preset path:maps/..."
    [GeneratedRegex(@"^(?<date>\d{4}-\d{2}-\d{2}) (?<time>\d{2}:\d{2}:\d{2}\.\d{3})(?<tz> [+-]\d{2}:\d{2})?\|(?<msg>.*)$")]
    private static partial Regex HeaderRx();

    [GeneratedRegex(@"Session mode: (?<mode>[^\s|]+)")]
    private static partial Regex SessionModeRx();

    [GeneratedRegex(@"(?:Select(?:ed)?Profile|PrepareSelectedProfileLocally|CompleteSelectedProfile) ProfileId:\w+")]
    private static partial Regex ProfileRx();

    [GeneratedRegex(@"scene preset path:(?<path>maps/[A-Za-z0-9_]+\.bundle)")]
    private static partial Regex ScenePathRx();

    [GeneratedRegex(@"Location: (?<map>[^,]+)")]
    private static partial Regex LocationRx();

    [GeneratedRegex(@"shortId: (?<id>[A-Z0-9]{6})")]
    private static partial Regex ShortIdRx();

    [GeneratedRegex(@"Init: pstrGameVersion: (?<v>\S+)")]
    private static partial Regex GameVersionRx();

    private const int MessageTypeFlea = 4;
    private const int MessageTypeTaskStarted = 10;
    private const int MessageTypeTaskFailed = 11;
    private const int MessageTypeTaskFinished = 12;
    private const string FleaSoldTemplate = "5bdabfb886f7743e152e867e 0";

    public static bool TryParseHeader(string line, out DateTimeOffset at, out string message)
    {
        at = default;
        message = "";
        var m = HeaderRx().Match(line);
        if (!m.Success) return false;

        var stamp = m.Groups["date"].Value + " " + m.Groups["time"].Value;
        if (m.Groups["tz"].Success)
        {
            if (!DateTimeOffset.TryParseExact(stamp + m.Groups["tz"].Value, "yyyy-MM-dd HH:mm:ss.fff zzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out at))
            {
                return false;
            }
        }
        else if (DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeLocal, out var local))
        {
            at = new DateTimeOffset(local);
        }
        else
        {
            return false;
        }

        message = m.Groups["msg"].Value;
        return true;
    }

    public static IEnumerable<LogEvent> Parse(LogEntry e)
    {
        var msg = e.Message;

        if (msg.Contains("Session mode: "))
        {
            var m = SessionModeRx().Match(msg);
            if (m.Success) yield return new SessionModeEvent(e.At, GameModes.FromLog(m.Groups["mode"].Value), m.Groups["mode"].Value);
            yield break;
        }

        if (msg.Contains("Profile ProfileId:") || msg.Contains("ProfileLocally ProfileId:"))
        {
            if (ProfileRx().IsMatch(msg)) yield return new ProfileSelectedEvent(e.At);
            yield break;
        }

        if (msg.Contains("scene preset path:"))
        {
            var m = ScenePathRx().Match(msg);
            if (m.Success) yield return new MapLoadingEvent(e.At, m.Groups["path"].Value);
            yield break;
        }

        if (msg.Contains("TRACE-NetworkGameCreate profileStatus"))
        {
            var location = LocationRx().Match(msg);
            var raidId = ShortIdRx().Match(msg);
            if (location.Success)
            {
                yield return new MatchFoundEvent(
                    e.At,
                    location.Groups["map"].Value.Trim(),
                    raidId.Success ? raidId.Groups["id"].Value : null,
                    msg.Contains("RaidMode: Online"));
            }
            yield break;
        }

        if (msg.Contains("|GameStarted"))
        {
            yield return new RaidStartedEvent(e.At);
            yield break;
        }

        if (msg.Contains("Network game matching aborted") || msg.Contains("Network game matching cancelled"))
        {
            yield return new MatchingAbortedEvent(e.At);
            yield break;
        }

        if (msg.Contains("Init: pstrGameVersion: "))
        {
            var m = GameVersionRx().Match(msg);
            yield return new MenuReachedEvent(e.At, m.Success ? m.Groups["v"].Value : "");
            yield break;
        }

        if (msg.Contains("Got notification | UserMatchOver"))
        {
            using var doc = TryJson(e.Json);
            var root = doc?.RootElement;
            yield return new RaidExitedEvent(e.At, Str(root, "location"), Str(root, "shortId"));
            yield break;
        }

        // The backend log gets the same "match over" notification straight off the socket. Since 1.3.5.1 that's
        // sometimes the only trace of a raid ending (a game error can stop the push-notifications line).
        if (msg.Contains("payloadType=userMatchOver"))
        {
            yield return new RaidExitedEvent(e.At, null, null);
            yield break;
        }

        if (msg.Contains("Got notification | ChatMessageReceived"))
        {
            foreach (var ev in ParseChatMessage(e))
            {
                yield return ev;
            }
        }
    }

    private static IEnumerable<LogEvent> ParseChatMessage(LogEntry e)
    {
        using var doc = TryJson(e.Json);
        if (doc == null) yield break;
        var root = doc.RootElement;
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) yield break;

        var type = Int(message, "type");
        var templateId = Str(message, "templateId") ?? "";

        if (type is MessageTypeTaskStarted or MessageTypeTaskFailed or MessageTypeTaskFinished)
        {
            var taskId = templateId.Split(' ', 2)[0];
            if (taskId.Length == 0) yield break;
            var change = type switch
            {
                MessageTypeTaskStarted => TaskChange.Started,
                MessageTypeTaskFailed => TaskChange.Failed,
                _ => TaskChange.Completed,
            };
            yield return new TaskChangedEvent(e.At, taskId, change, Str(root, "dialogId"), MessageItems(message));
        }
        else if (type == MessageTypeFlea && templateId == FleaSoldTemplate)
        {
            string? itemId = null;
            var count = 1;
            if (message.TryGetProperty("systemData", out var sys) && sys.ValueKind == JsonValueKind.Object)
            {
                itemId = Str(sys, "soldItem");
                count = Math.Max(1, Int(sys, "itemCount") ?? 1);
            }
            yield return new FleaSoldEvent(e.At, itemId, count);
        }
    }

    /// <summary>
    /// Top-level items attached to a message, e.g. {"items":{"stash":"x","data":[{"_tpl":"…","parentId":"x","upd":{"StackObjectsCount":580}}]}}.
    /// Parts inside an attached item (a gun's mods) have a different parent and are skipped.
    /// </summary>
    private static ItemStack[] MessageItems(JsonElement message)
    {
        if (!message.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) return [];
        if (!items.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var stash = Str(items, "stash");
        var totals = new Dictionary<string, int>();
        foreach (var item in data.EnumerateArray())
        {
            var tpl = Str(item, "_tpl");
            if (tpl == null) continue;
            if (stash != null && Str(item, "parentId") is { } parent && parent != stash) continue;
            var count = 1;
            if (item.TryGetProperty("upd", out var upd) && upd.ValueKind == JsonValueKind.Object)
            {
                count = Math.Max(1, Int(upd, "StackObjectsCount") ?? 1);
            }
            totals[tpl] = totals.GetValueOrDefault(tpl) + count;
        }
        return totals.Select(t => new ItemStack(t.Key, t.Value)).ToArray();
    }

    private static JsonDocument? TryJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out n)) return n;
        return null;
    }
}
