using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RaidDesk.GameData;

/// <summary>A picture from a quest's wiki guide: where to go or what to look for, with the wiki's caption.</summary>
/// <param name="Group">The guide's sub-heading it sits under ("Camera 1 - Third floor northern building").</param>
public sealed record WikiImage(string Url, string Caption, string? Group);

/// <summary>What the community wiki says about a quest: the trader's words and the guide's text and pictures.</summary>
/// <summary>A named place on a map with a known position: a map label, an extract, a locked door (by its key), a switch.</summary>
public sealed record Landmark(string Name, double X, double Z);

/// <summary>One place an objective is done: its <paramref name="Index"/>th zone on the map being shown.</summary>
public sealed record Spot(string ObjectiveId, int Index, double X, double Y, double Z);

/// <param name="Version">The parser that read it; pages read by an older one are fetched again.</param>
/// <param name="Locations">The infobox's "Location" maps ("Reserve"), or "Any".</param>
/// <param name="Notices">Banners at the top of the page ("This is a multiple choice quest ...").</param>
/// <param name="Objectives">The wiki's own objective list, "(Optional)" kept in the text.</param>
/// <param name="Warnings">Sentences from the banners, objectives and guide that say what fails the quest or what not to do.</param>
public sealed record WikiQuest(string Title, string Url, string? Dialogue, string[] Guide, WikiImage[] Images, DateTimeOffset FetchedAt, int Version = 0,
    string[]? Locations = null, string[]? Notices = null, string[]? Objectives = null, string[]? Warnings = null);

/// <summary>
/// Reads quest pages from the Escape from Tarkov wiki (escapefromtarkov.fandom.com, public, no account) and keeps them
/// in data\cache\wiki for a week. Pictures are fetched through RaidDesk and kept too, so a quest you've looked at
/// before shows its pictures offline.
/// </summary>
public sealed class WikiService : IDisposable
{
    private const string Api = "https://escapefromtarkov.fandom.com/api.php";
    private const string ImagePrefix = "https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly string _pages;
    private readonly string _images;
    private readonly HttpClient _http;
    private readonly ILogger<WikiService> _log;
    private readonly SemaphoreSlim _gate = new(2, 2); // be gentle with the wiki
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failed = new();

    public WikiService(AppPaths paths, ILogger<WikiService> log)
    {
        _pages = Path.Combine(paths.CacheDir, "wiki", "pages");
        _images = Path.Combine(paths.CacheDir, "wiki", "img");
        Directory.CreateDirectory(_pages);
        Directory.CreateDirectory(_images);
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RaidDesk", "0.2"));
    }

    /// <summary>The quest's page if it's already downloaded (any age), without going to the wiki.</summary>
    public WikiQuest? Cached(TaskInfo task) =>
        JsonFile.Read<WikiQuest>(Path.Combine(_pages, task.Id + ".json")) is { } c && c.Version == WikiParser.Version ? c : null;

    /// <summary>The quest's wiki page, from the cache when it's under a week old. Null when there's none or it can't be read.</summary>
    public async Task<WikiQuest?> QuestAsync(TaskInfo task, CancellationToken ct)
    {
        var title = WikiParser.TitleFromLink(task.WikiLink);
        if (title == null) return null;
        var file = Path.Combine(_pages, task.Id + ".json");
        var cached = JsonFile.Read<WikiQuest>(file);
        if (cached != null && cached.Version == WikiParser.Version && DateTimeOffset.Now - cached.FetchedAt < MaxAge) return cached;
        if (_failed.TryGetValue(task.Id, out var failedAt) && DateTimeOffset.Now - failedAt < RetryAfter) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            var url = $"{Api}?action=parse&page={Uri.EscapeDataString(title)}&prop=text&format=json&formatversion=2&redirects=1";
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(url, ct));
            if (!doc.RootElement.TryGetProperty("parse", out var parse) || !parse.TryGetProperty("text", out var text))
                throw new InvalidOperationException("the wiki has no page " + title);
            var quest = WikiParser.Parse(parse.TryGetProperty("title", out var t) ? t.GetString() ?? title : title,
                task.WikiLink, text.GetString() ?? "", DateTimeOffset.Now);
            JsonFile.Write(file, quest);
            _failed.TryRemove(task.Id, out _);
            return quest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogInformation("Wiki page for {Task} not read: {Error}", task.Name, ex.Message);
            _failed[task.Id] = DateTimeOffset.Now;
            return cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One of the wiki's pictures, kept after the first download. Only the wiki's own image host is fetched.</summary>
    public async Task<(byte[] Bytes, string ContentType)?> ImageAsync(string url, CancellationToken ct)
    {
        if (!url.StartsWith(ImagePrefix, StringComparison.Ordinal) || url.Contains("..")) return null;
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var hit = Directory.EnumerateFiles(_images, key + ".*").FirstOrDefault();
        if (hit != null) return (await File.ReadAllBytesAsync(hit, ct), TypeOf(hit));

        await _gate.WaitAsync(ct);
        try
        {
            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return null;
            var type = response.Content.Headers.ContentType?.MediaType ?? "image/png";
            if (!type.StartsWith("image/", StringComparison.Ordinal)) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var ext = type switch { "image/jpeg" => ".jpg", "image/webp" => ".webp", "image/gif" => ".gif", _ => ".png" };
            await File.WriteAllBytesAsync(Path.Combine(_images, key + ext), bytes, ct);
            return (bytes, type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogInformation("Wiki picture not downloaded: {Error}", ex.Message);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string TypeOf(string path) => Path.GetExtension(path) switch
    {
        ".jpg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "image/png",
    };

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}

/// <summary>Pulls the useful parts out of a wiki quest page's HTML, and pairs its pictures with the quest's objectives.</summary>
public static partial class WikiParser
{
    /// <summary>Raise when parsing changes, so cached pages are read again.</summary>
    public const int Version = 3;

    private static readonly HashSet<string> SkipSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dialogue", "Rewards", "Initial_Equipment", "Trivia", "Gallery_of_rewards",
    };

    private static readonly string[] Ordinals = ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"];

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "any", "for", "from", "with", "into", "inside", "near", "next", "that", "this", "your", "you",
        "on", "in", "at", "of", "to", "a", "an", "by", "or", "is", "it", "are", "be", "all", "its", "way", "spot",
        "location", "locate", "find", "obtain", "item", "items", "raid", "while",
    };

    [GeneratedRegex(@"<h2>.*?<span class=""mw-headline"" id=""([^""]+)""", RegexOptions.Singleline)]
    private static partial Regex H2Rx();

    [GeneratedRegex(@"<h3>.*?<span class=""mw-headline"" id=""[^""]*"">(.*?)</span>", RegexOptions.Singleline)]
    private static partial Regex H3Rx();

    [GeneratedRegex(@"<p class=""custom-quote(?:&#95;|_){2}text"">(.*?)</p>", RegexOptions.Singleline)]
    private static partial Regex QuoteRx();

    [GeneratedRegex(@"<p>(.*?)</p>", RegexOptions.Singleline)]
    private static partial Regex ParaRx();

    // A picture link: the full-size file on the wiki's image host, with the caption as its title (galleries)
    // or in a figcaption (thumbnails).
    [GeneratedRegex(@"<a href=""(https://static\.wikia\.nocookie\.net/[^""]+)""[^>]*class=""mw-file-description[^""]*""(?:[^>]*title=""([^""]*)"")?[^>]*>\s*<img[^>]*?alt=""([^""]*)""[^>]*?width=""(\d+)""", RegexOptions.Singleline)]
    private static partial Regex ImageRx();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRx();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRx();

    [GeneratedRegex(@"<table[^>]*class=""[^""]*navbox", RegexOptions.Singleline)]
    private static partial Regex NavboxRx();

    [GeneratedRegex(@"<td class=""ambox-text"">(.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex AmboxRx();

    [GeneratedRegex(@"<td class=""va-infobox-label""[^>]*>(.*?)</td>.*?<td class=""va-infobox-content""[^>]*>(.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex InfoRowRx();

    [GeneratedRegex(@"<a [^>]*>(.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex LinkTextRx();

    // A list item's own text, up to a nested list or its end.
    [GeneratedRegex(@"<li>(.*?)(?=<ul>|<ol>|</li>|<li>)", RegexOptions.Singleline)]
    private static partial Regex ListItemRx();

    [GeneratedRegex(@"<p>(.*?)</p>|<li>(.*?)(?=<ul>|<ol>|</li>|<li>)", RegexOptions.Singleline)]
    private static partial Regex GuideBlockRx();

    [GeneratedRegex(@"<table.*?</table>", RegexOptions.Singleline)]
    private static partial Regex TableRx();

    [GeneratedRegex(@"<ul class=""gallery.*?</ul>", RegexOptions.Singleline)]
    private static partial Regex GalleryRx();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z(])")]
    private static partial Regex SentenceRx();

    [GeneratedRegex(@"\bfail(s|ed|ure|ing)?\b|\bdo not\b|\bdon't\b|\bavoid\b|\bmust not\b|\bwithout dying\b|\bin one raid\b|\bwill not count\b|\bwon't count\b|\bdoes not count\b|\bdoesn't count\b|\bonly counts?\b|\bonly on\b", RegexOptions.IgnoreCase)]
    private static partial Regex WarnRx();

    /// <summary>"https://escapefromtarkov.fandom.com/wiki/Provide_Viewership" to "Provide_Viewership".</summary>
    public static string? TitleFromLink(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        var i = link.IndexOf("/wiki/", StringComparison.Ordinal);
        if (i < 0 || !link.Contains("escapefromtarkov.fandom.com", StringComparison.OrdinalIgnoreCase)) return null;
        var title = Uri.UnescapeDataString(link[(i + 6)..].Split('#', '?')[0]);
        return title.Length > 0 ? title : null;
    }

    public static WikiQuest Parse(string title, string url, string html, DateTimeOffset at)
    {
        var nav = NavboxRx().Match(html);
        if (nav.Success) html = html[..nav.Index];

        // Split into sections at each <h2>; the part before the first is the infobox.
        var heads = H2Rx().Matches(html);
        var sections = new List<(string Id, string Html)>();
        for (var i = 0; i < heads.Count; i++)
        {
            var end = i + 1 < heads.Count ? heads[i + 1].Index : html.Length;
            sections.Add((heads[i].Groups[1].Value, html[heads[i].Index..end]));
        }

        string? dialogue = null;
        if (sections.FirstOrDefault(s => s.Id == "Dialogue") is { Html: not null } d && QuoteRx().Match(d.Html) is { Success: true } q)
            dialogue = Paragraphs(q.Groups[1].Value);

        // The part before the first heading: warning banners and the infobox.
        var top = heads.Count > 0 ? html[..heads[0].Index] : html;
        var notices = AmboxRx().Matches(top).Select(m => Text(m.Groups[1].Value)).Where(t => t.Length > 0).Distinct().ToArray();
        string[]? locations = null;
        foreach (Match row in InfoRowRx().Matches(top))
        {
            if (!Text(row.Groups[1].Value).Equals("Location", StringComparison.OrdinalIgnoreCase)) continue;
            var links = LinkTextRx().Matches(row.Groups[2].Value).Select(m => Text(m.Groups[1].Value)).Where(t => t.Length > 0).ToArray();
            locations = links.Length > 0 ? links : [Text(row.Groups[2].Value)];
            break;
        }

        var wikiObjectives = new List<string>();
        if (sections.FirstOrDefault(s => s.Id == "Objectives") is { Html: not null } obj)
        {
            foreach (Match li in ListItemRx().Matches(obj.Html))
            {
                var text = Text(li.Groups[1].Value);
                if (text.Length > 0) wikiObjectives.Add(text);
            }
        }

        var guide = new List<string>();
        var images = new List<WikiImage>();
        foreach (var (id, part) in sections.Where(s => !SkipSections.Contains(s.Id)))
        {
            // Walk the section in order so each picture knows the sub-heading it's under.
            var marks = H3Rx().Matches(part).Select(m => (m.Index, Heading: Text(m.Groups[1].Value))).ToList();
            string? GroupAt(int index) => marks.LastOrDefault(m => m.Index < index).Heading;

            if (id.Equals("Guide", StringComparison.OrdinalIgnoreCase))
            {
                // Paragraphs and bullet points, in page order; not the item tables or picture galleries.
                var body = TableRx().Replace(GalleryRx().Replace(part, ""), "");
                foreach (Match p in GuideBlockRx().Matches(body))
                {
                    var text = Text(p.Groups[1].Success ? p.Groups[1].Value : p.Groups[2].Value);
                    if (text.Length >= 20 && !guide.Contains(text)) guide.Add(text);
                }
            }
            foreach (Match m in ImageRx().Matches(part))
            {
                if (int.Parse(m.Groups[4].Value) < 120) continue; // item icons, not places
                var caption = Text(m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : m.Groups[3].Value);
                var src = Scaled(WebUtility.HtmlDecode(m.Groups[1].Value));
                if (images.Any(x => x.Url == src)) continue;
                images.Add(new WikiImage(src, caption, GroupAt(m.Index)));
            }
        }
        var warnings = Warnings(notices.Concat(wikiObjectives).Concat(guide));
        return new WikiQuest(title.Replace('_', ' '), url, dialogue, [.. guide.Take(14)], [.. images.Take(40)], at, Version,
            locations, notices, [.. wikiObjectives], warnings);
    }

    /// <summary>
    /// Sentences that say what fails the quest or what not to do ("Marking any truck wheels on Customs will cause
    /// failure of this quest."), each once.
    /// </summary>
    public static string[] Warnings(IEnumerable<string> texts)
    {
        var found = new List<string>();
        foreach (var text in texts)
        {
            foreach (var sentence in SentenceRx().Split(text))
            {
                var s = sentence.Trim();
                if (s.Length < 12 || s.Length > 400 || !WarnRx().IsMatch(s)) continue;
                if (found.Any(f => f.Contains(s, StringComparison.OrdinalIgnoreCase) || s.Contains(f, StringComparison.OrdinalIgnoreCase))) continue;
                found.Add(s);
            }
        }
        return [.. found.Take(6)];
    }

    /// <summary>The maps the wiki says a quest is done on, as RaidDesk's map names. Null when it says "Any" or nothing.</summary>
    public static HashSet<string>? LocationNames(WikiQuest page, IEnumerable<string> mapNames)
    {
        if (page.Locations is not { Length: > 0 } locs) return null;
        var names = mapNames.Distinct().ToList();
        var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in locs)
        {
            var key = Norm(l);
            foreach (var n in names)
            {
                var nk = Norm(n);
                if (nk == key || (key.Length >= 4 && (nk.StartsWith(key) || key.StartsWith(nk)))) hits.Add(n);
            }
        }
        return hits.Count > 0 ? hits : null;
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Replace("streets of tarkov", "streets").Replace("the lab", "lab")
        .Where(char.IsLetterOrDigit).ToArray());

    // Some pages break the trader's lines with <br>, some with a literal "\n" typed into the text.
    private static string Paragraphs(string html) =>
        string.Join("\n", BrRx().Replace(html, "\n").Replace("\\n", "\n").Split('\n').Select(Text).Where(l => l.Length > 0));

    // The wiki serves any width on request; 640 wide is sharp in a hover card without being heavy.
    private static string Scaled(string src) => Sized(src, 640);

    /// <summary>The same wiki picture at another width (never wider than the original).</summary>
    public static string Sized(string src, int width)
    {
        var i = src.IndexOf("/revision/latest", StringComparison.Ordinal);
        if (i < 0) return src;
        var rest = src[(i + "/revision/latest".Length)..];
        var query = rest.IndexOf('?') is var q and >= 0 ? rest[q..] : "";
        return src[..i] + $"/revision/latest/scale-to-width-down/{width}" + query;
    }

    private static string Text(string html) =>
        SpaceRx().Replace(WebUtility.HtmlDecode(TagRx().Replace(html.Replace("&#95;", "_").Replace("\\n", " "), " ")), " ").Trim()
            .Replace(" ,", ",").Replace(" .", ".").Replace(" :", ":");

    /// <summary>
    /// Which of the wiki's pictures show where each objective is done. Numbered objectives ("Install the first camera")
    /// get the pictures labelled with that number ("Camera 1: ...") plus the unnumbered ones under the same sub-heading
    /// (the way there). Others get the pictures whose caption shares the most words with them, or a word no other
    /// objective of the quest uses ("microwave"). A quest with one place to go gets its whole guide. Best first.
    /// </summary>
    public static Dictionary<string, int[]> Match(IEnumerable<TaskObjective> objectives, IReadOnlyList<WikiImage> images, bool wholeGuide = true)
    {
        var list = objectives.ToList();
        var result = new Dictionary<string, int[]>();
        // Guides for quests on several maps often have a sub-heading per map ("Customs tripwire spot", "Factory ...").
        var mapsInGroups = images.Where(i => i.Group != null).SelectMany(i => Tokens(i.Group!).Intersect(Places)).ToHashSet();
        foreach (var o in list)
        {
            var picks = new List<int>();
            var n = OrdinalOf(o.Description);
            if (n == null && mapsInGroups.Count >= 2)
            {
                var where = Tokens(o.Description).Intersect(Places).ToHashSet();
                if (where.Count > 0)
                {
                    picks.AddRange(Enumerable.Range(0, images.Count)
                        .Where(i => images[i].Group is { } g && Tokens(g).Overlaps(where))
                        .OrderBy(i => IsMapShot(images[i]) ? 1 : 0)
                        .Take(6));
                }
            }
            if (n != null)
            {
                for (var i = 0; i < images.Count; i++)
                    if (LabelNumber(images[i].Caption) == n) picks.Add(i);
                // Same sub-heading, no number of its own: the way to that spot.
                foreach (var group in picks.Select(i => images[i].Group).Where(g => g != null).Distinct().ToList())
                {
                    for (var i = 0; i < images.Count; i++)
                        if (images[i].Group == group && !picks.Contains(i) && LabelNumber(images[i].Caption) == null) picks.Add(i);
                }
                // Or a sub-heading labelled with that number ("Cache 3 - Basement"; not "Boiler building - 3 Cargos").
                if (picks.Count == 0)
                {
                    for (var i = 0; i < images.Count; i++)
                        if (images[i].Group is { } g && LabelNumber(g) == n) picks.Add(i);
                }
            }
            if (picks.Count == 0)
            {
                // Map names and the objective's own number say nothing about which picture it is, and in a numbered
                // series ("Install the first / second / third camera") neither do the words the others share.
                var want = Tokens(o.Description);
                want.ExceptWith(Places);
                if (n != null)
                {
                    want.ExceptWith(Ordinals);
                    want.ExceptWith(list.Where(x => x != o && OrdinalOf(x.Description) != null).SelectMany(x => Tokens(x.Description)));
                }
                if (want.Count > 0)
                {
                    var scored = images.Select((img, i) => (i, Score: Tokens(img.Caption + " " + img.Group).Count(want.Contains)))
                        .Where(x => x.Score >= 2 && x.Score >= want.Count * 0.34)
                        .OrderByDescending(x => x.Score)
                        .ToList();
                    if (scored.Count > 0) picks.AddRange(scored.Where(x => x.Score == scored[0].Score).Take(3).Select(x => x.i));
                }
            }
            if (picks.Count == 0 && n == null)
            {
                // One telling word is enough when only this objective uses it ("The wanted microwave").
                var others = list.Where(x => x != o).SelectMany(x => Tokens(x.Description)).ToHashSet();
                var rare = Tokens(o.Description)
                    .Where(t => t.Length >= 5 && !others.Contains(t) && !Places.Contains(t) && !Ordinals.Contains(t))
                    .ToHashSet();
                if (rare.Count > 0)
                {
                    for (var i = 0; i < images.Count && picks.Count < 3; i++)
                        if (!IsMapShot(images[i]) && Tokens(images[i].Caption + " " + images[i].Group).Overlaps(rare)) picks.Add(i);
                }
            }
            if (picks.Count > 0) result[o.Id] = [.. picks.Take(6)];
        }

        // One place to go: the guide's pictures are the way there and the spot itself, in the guide's order.
        // Screenshots of the map come last; RaidDesk already shows the map.
        var located = list.Where(o => o.Zones.Length > 0 && !o.Optional).ToList();
        if (wholeGuide && located.Count == 1 && !result.ContainsKey(located[0].Id))
        {
            var used = result.Values.SelectMany(v => v).ToHashSet();
            var rest = Enumerable.Range(0, images.Count).Where(i => !used.Contains(i)).OrderBy(i => IsMapShot(images[i]) ? 1 : 0).Take(6).ToArray();
            if (rest.Length > 0) result[located[0].Id] = rest;
        }
        return result;
    }

    /// <summary>Every place a quest's objectives are done on one map, numbered per objective the way /api/map numbers them.</summary>
    public static Spot[] SpotsOn(TaskInfo task, IReadOnlySet<string> mapIds) =>
        [.. task.Objectives.Where(o => !task.IsHidden(o.Id)).SelectMany(o => o.Zones.Where(z => mapIds.Contains(z.MapId))
            .Select((z, i) => new Spot(o.Id, i, z.Position.X, z.Position.Y, z.Position.Z)))];

    private const double NearLandmark = 75;  // metres from a spot to the landmark its pictures name
    private const double SameLandmark = 20;  // pictures of landmarks this much further away still count as "there"
    private const double SameLevel = 1.5;    // spots within this height of each other are on one floor

    /// <summary>
    /// The pictures for each spot ("objectiveId:index"). Pictures are tied to places on the map by the names in their
    /// captions and sub-headings: map labels ("Warehouse 17"), extracts ("Boiler Room"), doors ("Dorm room 203").
    /// A spot gets the pictures of the nearest named place, and when those name floors ("Cargo on the second floor")
    /// and the quest has spots at several heights there, the floor that matches its height. A spot whose objective
    /// has its own labelled picture keeps it. Otherwise the objective's pictures.
    /// </summary>
    public static Dictionary<string, int[]> MatchSpots(IEnumerable<TaskObjective> objectives, IReadOnlyList<WikiImage> images,
        IReadOnlyList<Spot> spots, IReadOnlyList<Landmark> landmarks)
    {
        var result = new Dictionary<string, int[]>();
        if (spots.Count == 0 || images.Count == 0) return result;
        var list = objectives.ToList();
        var labelled = Match(list, images, wholeGuide: false);
        var any = Match(list, images);
        var anchors = Anchors(images, landmarks);
        var near = spots.ToDictionary(s => s, s => NearestPlace(s, anchors));
        var spotsPerObjective = spots.GroupBy(s => s.ObjectiveId).ToDictionary(g => g.Key, g => g.Count());

        foreach (var s in spots)
        {
            var key = $"{s.ObjectiveId}:{s.Index}";
            var (pictures, place) = near[s];
            var here = pictures.Count > 0 ? ForFloor(s, pictures, [.. spots.Where(x => near[x].Place == place)], images).ToList() : [];
            if (spotsPerObjective[s.ObjectiveId] == 1 && labelled.TryGetValue(s.ObjectiveId, out var own))
            {
                // Its own labelled picture first; when that's of the same place, the rest of the place's pictures too.
                result[key] = own.Any(here.Contains)
                    ? [.. own.Where(i => !IsMapShot(images[i]))
                        .Concat(here.Where(i => !IsMapShot(images[i])))
                        .Concat(own.Concat(here).Where(i => IsMapShot(images[i])))
                        .Distinct().Take(6)]
                    : own;
                continue;
            }
            if (here.Count > 0) { result[key] = [.. here.Take(6)]; continue; }
            if (any.TryGetValue(s.ObjectiveId, out var guide)) result[key] = guide;
        }
        return result;
    }

    // Words in a place's name that don't help find it in a caption.
    private static readonly HashSet<string> PlaceNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "key", "marked", "exfil", "extract", "extraction", "flare", "coop",
    };

    // Words too common to stand for one place by themselves ("the room", "the building").
    private static readonly HashSet<string> PlaceGeneric = new(StringComparer.OrdinalIgnoreCase)
    {
        "room", "building", "basement", "house", "floor", "road", "gate", "bridge", "station", "checkpoint", "office",
        "stair", "stairs", "door", "entrance", "passage", "tower", "ridge", "roadblock", "warehouse", "garage", "street",
        "power", "north", "south", "east", "west", "northern", "southern", "eastern", "western", "small", "railroad",
        "railway", "bunker", "storage", "trail", "village", "sniper", "military", "construction", "portable",
    };

    /// <summary>For each picture, the named places it shows: from its caption, else carried on from the pictures
    /// before it under the same sub-heading (a guide goes "Room 203 marked on map", "The bank case under the bed").</summary>
    private static List<Landmark>[] Anchors(IReadOnlyList<WikiImage> images, IReadOnlyList<Landmark> landmarks)
    {
        var places = landmarks
            .Select(l => (Place: l, Words: PlaceWords(l.Name).Where(w => !PlaceNoise.Contains(w) && !Stop.Contains(w)).ToList()))
            .Where(x => x.Words.Count > 0)
            .ToList();
        // A word only one place uses can stand for it alone: "Boiler building" is the Boiler Room extract's building.
        var uses = places.SelectMany(x => x.Words.Distinct()).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());

        // All the place's words are in the text, and its numbers follow the same word ("warehouse 17", "room 203"):
        // "Warehouse 17 - 3 Cargos" is not Warehouse 3.
        static bool Names(List<string> place, List<string> text)
        {
            for (var k = 0; k < place.Count; k++)
            {
                var w = place[k];
                if (!w.All(char.IsDigit)) { if (!text.Contains(w)) return false; continue; }
                var before = k > 0 ? place[k - 1] : null;
                var found = false;
                for (var j = 0; j < text.Count && !found; j++)
                    found = text[j] == w && (before == null || (j > 0 && text[j - 1] == before));
                if (!found) return false;
            }
            return true;
        }

        List<Landmark> Find(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return [];
            var words = PlaceWords(text);
            return [.. places
                .Where(x => Names(x.Words, words)
                    || x.Words.Any(w => w.Length >= 5 && uses[w] == 1 && !char.IsDigit(w[0]) && !PlaceGeneric.Contains(w) && words.Contains(w)))
                .Select(x => x.Place)];
        }

        var result = new List<Landmark>[images.Count];
        List<Landmark> carried = [];
        string? group = null;
        for (var i = 0; i < images.Count; i++)
        {
            if (i == 0 || images[i].Group != group)
            {
                group = images[i].Group;
                carried = Find(group);
            }
            var own = Find(images[i].Caption);
            if (own.Count > 0) carried = own;
            result[i] = carried;
        }
        return result;
    }

    /// <summary>The pictures of the named place nearest the spot (within reach), and that place.</summary>
    private static (List<int> Pictures, Landmark? Place) NearestPlace(Spot s, List<Landmark>[] anchors)
    {
        var distance = new double[anchors.Length];
        Landmark? closest = null;
        var best = double.MaxValue;
        for (var i = 0; i < anchors.Length; i++)
        {
            distance[i] = double.MaxValue;
            foreach (var l in anchors[i])
            {
                var d = Math.Sqrt((l.X - s.X) * (l.X - s.X) + (l.Z - s.Z) * (l.Z - s.Z));
                if (d < distance[i]) distance[i] = d;
                if (d < best) { best = d; closest = l; }
            }
        }
        if (best > NearLandmark) return ([], null);
        return ([.. Enumerable.Range(0, anchors.Length).Where(i => distance[i] <= best + SameLandmark)], closest);
    }

    /// <summary>Pictures for the spot's own floor first, then the way there, then map screenshots.</summary>
    private static IEnumerable<int> ForFloor(Spot s, List<int> pictures, List<Spot> samePlace, IReadOnlyList<WikiImage> images)
    {
        var floorOf = pictures.ToDictionary(i => i, i => FloorOf(images[i].Caption));
        var floors = floorOf.Values.OfType<int>().Distinct().Order().ToList();
        int? mine = null;
        if (floors.Count >= 2)
        {
            var levels = new List<double>();
            foreach (var y in samePlace.Select(x => x.Y).Order())
                if (levels.Count == 0 || y - levels[^1] > SameLevel) levels.Add(y);
            if (levels.Count >= 2)
            {
                var r = levels.FindLastIndex(l => s.Y >= l - 0.01);
                if (r < 0) r = 0;
                var k = levels.Count == floors.Count ? r : (int)Math.Round(r * (floors.Count - 1.0) / (levels.Count - 1));
                mine = floors[Math.Clamp(k, 0, floors.Count - 1)];
            }
        }
        var ordered = new List<int>();
        if (mine != null) ordered.AddRange(pictures.Where(i => floorOf[i] == mine));
        ordered.AddRange(pictures.Where(i => (mine == null || floorOf[i] == null) && !IsMapShot(images[i]) && !ordered.Contains(i)));
        ordered.AddRange(pictures.Where(i => (mine == null || floorOf[i] == null) && IsMapShot(images[i]) && !ordered.Contains(i)));
        return ordered;
    }

    // Words in order, lower case, plurals folded ("dorms" = "dorm"), numbers kept however short.
    private static List<string> PlaceWords(string s) =>
        [.. Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+")
            .Where(w => w.Length >= 3 || (w.Length > 0 && w.All(char.IsDigit)))
            .Select(w => w.Length > 4 && w.EndsWith('s') && !w.All(char.IsDigit) ? w[..^1] : w)];

    private static int? FloorOf(string caption)
    {
        var m = Regex.Match(caption, @"\b(ground|first|1st|second|2nd|third|3rd|fourth|4th|fifth|5th|top)\s+floor\b|\b(basement|roof)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Value.ToLowerInvariant().Split(' ')[0] switch
        {
            "ground" or "first" or "1st" => 1,
            "second" or "2nd" => 2,
            "third" or "3rd" => 3,
            "fourth" or "4th" => 4,
            "fifth" or "5th" => 5,
            "basement" => 0,
            _ => 10,
        };
    }

    // Map names: every objective on a map says "on Customs", so they tell pictures apart no better than "the".
    private static readonly HashSet<string> Places =
        Tokens("Customs Woods Shoreline Interchange Reserve Lighthouse Factory Streets Tarkov Laboratory Labs Ground Zero");

    private static bool IsMapShot(WikiImage image) => Regex.IsMatch(image.Caption, @"\bmap\b", RegexOptions.IgnoreCase);

    private static int? OrdinalOf(string text)
    {
        var words = text.ToLowerInvariant().Split([' ', ',', ':', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Ordinals.Length; i++)
            if (words.Contains(Ordinals[i])) return i + 1;
        return null;
    }

    // "Camera 1: In the ..." or "Spot 2 - ..." or "1st cache" labels a picture with a number; a number later in
    // the caption ("Way from spot 4 to spot 2", "the third floor") doesn't.
    private static int? LabelNumber(string caption)
    {
        var m = Regex.Match(caption, @"^\s*(?:[A-Za-z-]+\s+){0,2}#?(\d{1,2})(?:st|nd|rd|th)?\b\s*[:.)\-–]");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    private static HashSet<string> Tokens(string s) =>
        s.ToLowerInvariant().Split(s.Where(c => !char.IsLetterOrDigit(c)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3 && !Stop.Contains(t))
            .Select(t => t.EndsWith('s') && t.Length > 4 ? t[..^1] : t)
            .ToHashSet();
}
