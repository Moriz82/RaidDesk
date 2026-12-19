using System.Text;
using RaidDesk.Logs;

namespace RaidDesk.Tests;

public class LogTests
{
    private const string TaskFinishedEntry =
        "2026-12-18 13:00:00.123 -06:00|1.3.5.1.49322|Info|push-notifications|Got notification | ChatMessageReceived\n" +
        "{\n" +
        "  \"type\": \"new_message\",\n" +
        "  \"dialogId\": \"54cb50c76803fa8b248b4571\",\n" +
        "  \"message\": {\n" +
        "    \"type\": 12,\n" +
        "    \"templateId\": \"5936d90786f7742b1420ba5b successMessageText 0\",\n" +
        "    \"text\": \"done {not a brace}\",\n" +
        "    \"hasRewards\": true\n" +
        "  }\n" +
        "}\n";

    private static List<LogEvent> ParseAll(string text)
    {
        var path = TempFile(text);
        var tail = new LogFileTail(path, 0);
        return tail.ReadNew().SelectMany(LogParser.Parse).ToList();
    }

    private static string TempFile(string content)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "test-tmp");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Guid.NewGuid() + ".log");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void Header_with_timezone_parses()
    {
        Assert.True(LogParser.TryParseHeader("2026-12-18 13:00:00.123 -06:00|Info|application|hello", out var at, out var msg));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 13, 0, 0, 123, TimeSpan.FromHours(-6)), at);
        Assert.Equal("Info|application|hello", msg);
    }

    [Fact]
    public void Task_finished_notification_becomes_completed_event()
    {
        var ev = Assert.Single(ParseAll(TaskFinishedEntry));
        var t = Assert.IsType<TaskChangedEvent>(ev);
        Assert.Equal("5936d90786f7742b1420ba5b", t.TaskId);
        Assert.Equal(TaskChange.Completed, t.Change);
        Assert.Equal("54cb50c76803fa8b248b4571", t.TraderId);
    }

    [Theory]
    [InlineData("Regular", "pvp")]
    [InlineData("Pve", "pve")]
    [InlineData("PvpSeason", "seasonal")]
    public void Session_mode_maps_to_our_modes(string raw, string expected)
    {
        var events = ParseAll($"2026-12-18 13:00:00.000 -06:00|Info|application|Session mode: {raw}\n" +
                              "2026-12-18 13:00:01.000 -06:00|Info|application|next\n");
        var mode = Assert.IsType<SessionModeEvent>(events[0]);
        Assert.Equal(expected, mode.Mode);
    }

    [Fact]
    public void Raid_lifecycle_lines_are_recognised()
    {
        var events = ParseAll(
            "2026-12-18 13:00:00.000 -06:00|Info|application|scene preset path:maps/customs_preset.bundle rcid:x\n" +
            "2026-12-18 13:01:00.000 -06:00|Info|application|TRACE-NetworkGameCreate profileStatus: 'Profileid: x, Status: Busy, RaidMode: Online, Ip: y, Port: 1, Location: bigmap, Sid: z, GameMode: deathmatch, shortId: AB12CD'\n" +
            "2026-12-18 13:01:30.000 -06:00|Info|application|GameStarted:123 real:456\n" +
            "2026-12-18 13:30:00.000 -06:00|Info|push-notifications|Got notification | UserMatchOver\n" +
            "{\n  \"location\": \"bigmap\",\n  \"shortId\": \"AB12CD\"\n}\n");

        Assert.Collection(events,
            e => Assert.Equal("maps/customs_preset.bundle", Assert.IsType<MapLoadingEvent>(e).ScenePath),
            e =>
            {
                var m = Assert.IsType<MatchFoundEvent>(e);
                Assert.Equal("bigmap", m.LocationId);
                Assert.Equal("AB12CD", m.RaidId);
                Assert.True(m.Online);
            },
            e => Assert.IsType<RaidStartedEvent>(e),
            e => Assert.Equal("AB12CD", Assert.IsType<RaidExitedEvent>(e).RaidId));
    }

    [Fact]
    public void A_match_over_on_the_backend_socket_ends_the_raid()
    {
        var events = ParseAll(
            "2026-12-19 16:15:45.095|1.3.5.1.49322|Info|backend|WebSocketSharp - binary message received: type=Notification, trackingId=6b270210d1f278dc0418238d, payloadType=userMatchOver, payloadLength=389\n" +
            "2026-12-19 16:16:16.014|1.3.5.1.49322|Info|backend|WebSocketSharp - binary message received: type=Notification, trackingId=6b27022fa25bc99a9a0f0daf, payloadType=groupMatchRaidNotReady, payloadLength=300\n");
        var end = Assert.Single(events);
        Assert.Equal(new DateTime(2026, 12, 19, 16, 15, 45, 95), Assert.IsType<RaidExitedEvent>(end).At.DateTime);
    }

    [Fact]
    public void Tail_handles_entries_split_across_reads_and_resumes_from_committed_offset()
    {
        var path = TempFile("");
        var tail = new LogFileTail(path, 0);
        var bytes = Encoding.UTF8.GetBytes(TaskFinishedEntry + "2026-12-18 13:00:05.000 -06:00|Info|application|Session mode: Pve\n");

        // Write the file in awkward pieces: mid-line and mid-JSON.
        var events = new List<LogEvent>();
        foreach (var cut in new[] { 37, 120, 260, bytes.Length })
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(bytes, 0, cut);
            }
            events.AddRange(tail.ReadNew().SelectMany(LogParser.Parse));
        }

        Assert.IsType<TaskChangedEvent>(Assert.Single(events));
        // The last header has no body yet, so it isn't committed: a restart re-reads it.
        Assert.Equal(TaskFinishedEntry.Length, tail.CommittedOffset);

        var resumed = new LogFileTail(path, tail.CommittedOffset);
        Assert.Empty(resumed.ReadNew()); // still open until idle or next header
    }

    [Fact]
    public void Multibyte_characters_survive_chunk_boundaries()
    {
        var text = "2026-12-18 13:00:00.000 -06:00|Info|application|Session mode: Regular Привет\n" +
                   "2026-12-18 13:00:01.000 -06:00|Info|application|x\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        var path = TempFile("");
        var tail = new LogFileTail(path, 0);
        // Cut one byte into the second Cyrillic letter, i.e. in the middle of a 2-byte character.
        var cut = Encoding.UTF8.GetByteCount(text[..(text.IndexOf('П') + 1)]) + 1;
        var events = new List<LogEvent>();
        foreach (var n in new[] { cut, bytes.Length })
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(bytes, 0, n);
            }
            events.AddRange(tail.ReadNew().SelectMany(LogParser.Parse));
        }
        Assert.Equal("pvp", Assert.IsType<SessionModeEvent>(Assert.Single(events)).Mode);
    }

    [Fact]
    public void Screenshot_file_name_gives_position()
    {
        Assert.True(ScreenshotWatcher.TryParse(
            "2026-12-18[13-05]_123.45, 6.78, -90.12_0.0, 0.70711, 0.0, 0.70711_12.34 (0).png",
            out var x, out var y, out var z, out var yaw));
        Assert.Equal(123.45, x);
        Assert.Equal(6.78, y);
        Assert.Equal(-90.12, z);
        Assert.Equal(90, yaw, 1);
        Assert.False(ScreenshotWatcher.TryParse("random.png", out _, out _, out _, out _));
    }
}
