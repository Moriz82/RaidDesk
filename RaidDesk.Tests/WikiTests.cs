using RaidDesk.GameData;

namespace RaidDesk.Tests;

public class WikiTests
{
    // Trimmed from the wiki's real "Provide Viewership" page (same markup, fewer attributes).
    private const string Page = """
        <div class="mw-parser-output"><table class="va-infobox"><tr><td><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/1/11/Photo_Hunt_Banner.png/revision/latest?cb=1" class="mw-file-description image"><img alt="Photo Hunt Banner.png" src="x" width="300" height="150"></a></td></tr></table>
        <h2><span class="mw-headline" id="Dialogue">Dialogue</span></h2>
        <div class="custom-quote-wrapper"><div class="custom-quote"><p class="custom-quote&#95;&#95;text">Greetings, gladiator! Judging by the fact that you&#39;re still in one piece, you&#39;ve developed a good skill set.</p></div></div>
        <h2><span class="mw-headline" id="Objectives">Objectives</span></h2>
        <ul><li>Install the first <a href="/wiki/WI-FI_Camera" title="WI-FI Camera">WI-FI Camera</a> Inside the industrial plant on Customs</li></ul>
        <h2><span class="mw-headline" id="Rewards">Rewards</span></h2>
        <div class="custom-quote-wrapper"><div class="custom-quote"><p class="custom-quote&#95;&#95;text">There he is, a true Tarkov warrior!</p></div></div>
        <h2><span class="mw-headline" id="Initial_Equipment">Initial Equipment</span></h2>
        <table class="wikitable"><tr><td><span typeof="mw:File"><a href="/wiki/WI-FI_Camera" title="WI-FI Camera"><img alt="WIFI Camera Icon" src="data:image/gif;base64,R0" width="64" height="64"></a></span></td></tr></table>
        <h2><span class="mw-headline" id="Guide">Guide</span></h2>
        <p>In this quest you first have to install 4 <a href="/wiki/WI-FI_Camera" title="WI-FI Camera">WI-FI Cameras</a> in the industrial plant on Customs.
        </p>
        <li style="display: inline-block;"><ul class="gallery mw-gallery-packed">
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/c/ca/Provide_Viewership_map.png/revision/latest?cb=20260404152652" class="mw-file-description image" title="Kill area marked on map"><img alt="Kill area marked on map" src="https://static.wikia.nocookie.net/x/scale-to-width-down/483?cb=1" decoding="async" loading="lazy" width="322" height="169" class="mw-file-element"></a></span></div>
        			<div class="gallerytext">Kill area marked on map</div></li>
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/2/2a/Provide_Viewership_building.png/revision/latest?cb=20250323133453" class="mw-file-description image" title="The industrial plant"><img alt="The industrial plant" src="x" width="300" height="169"></a></span></div></li>
        </ul></li>
        <h3><span class="mw-headline" id="Camera_4_and_2_-_First_floor_garage_and_northern_building">Camera 4 and 2 - First floor garage and northern building</span><span class="mw-editsection">[edit]</span></h3>
        <li style="display: inline-block;"><ul class="gallery mw-gallery-packed">
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/9/94/Provide_Viewership_spot_4.png/revision/latest?cb=20251005213538" class="mw-file-description image" title="Camera 4: In the garage at the stacked barrels in front of the truck"><img alt="Camera 4: In the garage at the stacked barrels in front of the truck" src="data:image/gif;base64,R0" width="300" height="169"></a></span></div></li>
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/5/54/Provide_Viewership_4_to_2.png/revision/latest?cb=20251012201933" class="mw-file-description image" title="Way from camera spot 4 to spot 2"><img alt="Way from camera spot 4 to spot 2" src="data:image/gif;base64,R0" width="300" height="169"></a></span></div></li>
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/a/a1/Provide_Viewership_spot_2.png/revision/latest?cb=20251005220142" class="mw-file-description image" title="Camera 2: In the northern building at brick pallets"><img alt="Camera 2: In the northern building at brick pallets" src="data:image/gif;base64,R0" width="300" height="169"></a></span></div></li>
        </ul></li>
        <h3><span class="mw-headline" id="Camera_1_-_Third_floor_northern_building">Camera 1 - Third floor northern building</span></h3>
        <li style="display: inline-block;"><ul class="gallery mw-gallery-packed">
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/b/b1/Provide_Viewership_spot_1_way.png/revision/latest?cb=20251005220501" class="mw-file-description image" title="Staircase to the third floor on the second floor"><img alt="Staircase to the third floor on the second floor" src="data:image/gif;base64,R0" width="300" height="169"></a></span></div></li>
        		<li class="gallerybox"><div class="thumb"><span typeof="mw:File"><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/7/72/Provide_Viewership_spot_1.png/revision/latest?cb=20251005220710" class="mw-file-description image" title="Camera 1: At the three blue barrels farthest from the staircase"><img alt="Camera 1: At the three blue barrels farthest from the staircase" src="data:image/gif;base64,R0" width="300" height="169"></a></span></div></li>
        </ul></li>
        <table cellspacing="0" cellpadding="0" class="navbox va-navbox-border"><tr><td><a href="https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/0/00/Nav.png/revision/latest?cb=1" class="mw-file-description image" title="Nav"><img alt="Nav" src="x" width="300"></a></td></tr></table>
        </div>
        """;

    private static TaskObjective Obj(string id, string text) => new(id, text, "plantItem", false, 1, false, [], [], []);

    [Fact]
    public void Quest_page_gives_the_traders_words_the_guide_and_its_pictures()
    {
        var q = WikiParser.Parse("Provide_Viewership", "https://escapefromtarkov.fandom.com/wiki/Provide_Viewership", Page, DateTimeOffset.Now);

        Assert.Equal("Provide Viewership", q.Title);
        Assert.Equal("Greetings, gladiator! Judging by the fact that you're still in one piece, you've developed a good skill set.", q.Dialogue);
        Assert.Contains(q.Guide, g => g.StartsWith("In this quest you first have to install 4 WI-FI Cameras"));

        // Guide pictures only: not the infobox banner, the 64px item icon, or the navigation box at the bottom.
        Assert.Equal(new[]
        {
            "Kill area marked on map", "The industrial plant",
            "Camera 4: In the garage at the stacked barrels in front of the truck", "Way from camera spot 4 to spot 2",
            "Camera 2: In the northern building at brick pallets",
            "Staircase to the third floor on the second floor", "Camera 1: At the three blue barrels farthest from the staircase",
        }, q.Images.Select(i => i.Caption).ToArray());
        Assert.Equal("Camera 1 - Third floor northern building", q.Images[6].Group);
        Assert.Null(q.Images[0].Group);
        // Asked for at a size that suits a hover card.
        Assert.Equal("https://static.wikia.nocookie.net/escapefromtarkov_gamepedia/images/7/72/Provide_Viewership_spot_1.png/revision/latest/scale-to-width-down/640?cb=20251005220710", q.Images[6].Url);
    }

    [Fact]
    public void Pictures_go_to_the_objective_they_show()
    {
        var q = WikiParser.Parse("Provide_Viewership", "", Page, DateTimeOffset.Now);
        var objectives = new[]
        {
            Obj("cam1", "Install the first WI-FI Camera inside the industrial plant on Customs"),
            Obj("cam2", "Install the second WI-FI Camera inside the industrial plant on Customs"),
            Obj("cam4", "Install the fourth WI-FI Camera inside the industrial plant on Customs"),
            Obj("cam3", "Install the third WI-FI Camera inside the industrial plant on Customs"),
            Obj("kill", "Eliminate any target inside the industrial plant on Customs"),
            Obj("other", "Survive and extract from Woods"),
        };

        var m = WikiParser.Match(objectives, q.Images);

        // The numbered spot first, then the way there from the same sub-heading.
        Assert.Equal(new[] { 6, 5 }, m["cam1"]);
        Assert.Equal(new[] { 4, 3 }, m["cam2"]);
        Assert.Equal(new[] { 2, 3 }, m["cam4"]);
        Assert.False(m.ContainsKey("cam3"), "no picture is labelled camera 3 here");
        Assert.Equal(new[] { 1 }, m["kill"]); // "The industrial plant"
        Assert.False(m.ContainsKey("other"));
    }

    private static readonly ObjectiveZone[] Spot = [new("customs", new Vec3(0, 0, 0), [])];

    [Fact]
    public void A_quest_with_one_place_to_go_gets_its_whole_guide_with_map_shots_last()
    {
        // Private Club: no caption shares a word with "Locate and obtain Skier's wallet on Customs".
        var images = new WikiImage[]
        {
            new("u0", "Warehouse 17 location marked on map", null),
            new("u1", "Warehouse 17 southern entrance", null),
            new("u2", "Way to the room on the second floor", null),
            new("u3", "First spawn on the floor under the shelf next to the door", null),
        };
        var objectives = new[]
        {
            new TaskObjective("find", "Locate and obtain Skier's wallet on Customs", "findQuestItem", false, 1, false, [], [], Spot),
            new TaskObjective("give", "Hand over the wallet", "giveQuestItem", false, 1, false, [], [], []),
        };

        var m = WikiParser.Match(objectives, images);

        Assert.Equal(new[] { 1, 2, 3, 0 }, m["find"]);
        Assert.False(m.ContainsKey("give"));
    }

    [Fact]
    public void One_telling_word_finds_the_picture_when_the_quest_has_several_places()
    {
        // Chumming: three stashes on three maps; only the Customs one mentions a microwave.
        var images = new WikiImage[]
        {
            new("u0", "The wanted microwave", null),
            new("u1", "The goldchains have to be placed inside the open microwave", null),
            new("u2", "Cabin marked on map", null),
            new("u3", "Cabin #2 at the lumber yard", null),
        };
        var objectives = new[]
        {
            new TaskObjective("customs", "Stash Golden neck chains in the microwave on the 3rd floor of the dorm on Customs", "plantItem", false, 1, false, [], [], Spot),
            new TaskObjective("woods", "Stash Golden neck chains under the mattress next to the cabin at the lumber yard on Woods", "plantItem", false, 1, false, [], [], Spot),
            new TaskObjective("shore", "Stash Golden neck chains in the bathroom on Shoreline", "plantItem", false, 1, false, [], [], Spot),
        };

        var m = WikiParser.Match(objectives, images);

        Assert.Equal(new[] { 0, 1 }, m["customs"]);
        Assert.Equal(new[] { 3 }, m["woods"]); // "cabin", "lumber", "yard"; not the map shot
        Assert.False(m.ContainsKey("shore"));
    }

    [Fact]
    public void Counts_map_names_and_floors_do_not_pass_for_a_numbered_spot()
    {
        // Abandoned Cargo: "Locate the first cargo" is not the "- 1 Cargo" sub-heading, the "first floor" or "customs".
        var images = new WikiImage[]
        {
            new("u0", "Cargo location marked on map", "Red customs control warehouse - 1 Cargo"),
            new("u1", "Cargo on the west side of the warehouse", "Red customs control warehouse - 1 Cargo"),
            new("u2", "Cargo on the first floor", "Warehouse 17 - 3 Cargos"),
            new("u3", "Cargo next to the showers", "Boiler building - 3 Cargos"),
        };
        var objectives = new[]
        {
            new TaskObjective("mark", "Mark any of the special TerraGroup cargo boxes with an MS2000 Marker on Customs", "mark", false, 1, false, [], [], Spot),
            new TaskObjective("first", "Locate the first special TerraGroup cargo on Customs", "visit", true, 1, false, [], [], Spot),
            new TaskObjective("third", "Locate the third special TerraGroup cargo on Customs", "visit", true, 1, false, [], [], Spot),
        };

        var m = WikiParser.Match(objectives, images);

        Assert.False(m.ContainsKey("first"));
        Assert.False(m.ContainsKey("third"));
        Assert.Equal(new[] { 1, 2, 3, 0 }, m["mark"]); // the one place-bound objective: the whole guide
    }

    [Fact]
    public void A_guide_split_by_map_gives_each_objective_its_own_maps_section()
    {
        // Every Hunter Knows This: one tripwire spot on Factory, one on Customs.
        var images = new WikiImage[]
        {
            new("u0", "Location marked on map", "Factory tripwire spot"),
            new("u1", "The spot", "Factory tripwire spot"),
            new("u2", "Location marked on map", "Customs tripwire spot"),
            new("u3", "The spot", "Customs tripwire spot"),
        };
        var objectives = new[]
        {
            new TaskObjective("customs", "Locate a good tripwire installation spot at the three-story dorm stairs on Customs", "visit", false, 1, false, [], [], Spot),
            new TaskObjective("factory", "Locate a good tripwire installation spot on Factory", "visit", false, 1, false, [], [], Spot),
        };

        var m = WikiParser.Match(objectives, images);

        Assert.Equal(new[] { 3, 2 }, m["customs"]);
        Assert.Equal(new[] { 1, 0 }, m["factory"]);
    }

    [Fact]
    public void Traders_words_keep_their_paragraphs()
    {
        // Abandoned Cargo's page has a literal "\n\n" typed into the quote; others use <br>.
        const string page = """
            <h2><span class="mw-headline" id="Dialogue">Dialogue</span></h2>
            <p class="custom-quote&#95;&#95;text">Good afternoon. It may contain biological samples.\n\nShipments of this nature<br/>were  evacuated.</p>
            """;

        var q = WikiParser.Parse("Abandoned_Cargo", "", page, DateTimeOffset.Now);

        Assert.Equal("Good afternoon. It may contain biological samples.\nShipments of this nature\nwere evacuated.", q.Dialogue);
        Assert.Equal(WikiParser.Version, q.Version);
    }

    [Theory]
    [InlineData("https://escapefromtarkov.fandom.com/wiki/Provide_Viewership", "Provide_Viewership")]
    [InlineData("https://escapefromtarkov.fandom.com/wiki/Chemical_-_Part_1#Guide", "Chemical_-_Part_1")]
    [InlineData("https://escapefromtarkov.fandom.com/wiki/Gunsmith_-_Part_1%3F", "Gunsmith_-_Part_1?")]
    [InlineData("https://example.com/wiki/Other", null)]
    [InlineData("", null)]
    public void Page_title_comes_from_the_quest_wiki_link(string link, string? title) =>
        Assert.Equal(title, WikiParser.TitleFromLink(link));
}
