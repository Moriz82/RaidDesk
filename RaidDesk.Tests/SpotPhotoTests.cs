using System.Text.Json;
using RaidDesk.GameData;
using Xunit;

namespace RaidDesk.Tests;

public class SpotPhotoTests
{
    private static readonly ObjectiveZone[] Zone = [new("customs", new Vec3(0, 0, 0), [])];

    // Abandoned Cargo's guide (trimmed): one sub-heading per building, cargo pictures by floor.
    private static readonly WikiImage[] Cargo =
    [
        new("u0", "Cargo location marked on map", "Red customs control warehouse - 1 Cargo"),
        new("u1", "Cargo on the west side of the warehouse", "Red customs control warehouse - 1 Cargo"),
        new("u2", "Warehouse 17 location marked on map", "Warehouse 17 - 3 Cargos"),
        new("u3", "Warehouse 17 southern entrance", "Warehouse 17 - 3 Cargos"),
        new("u4", "Cargo on the first floor", "Warehouse 17 - 3 Cargos"),
        new("u5", "Cargo on the second floor in the staircase behind the wall paintings", "Warehouse 17 - 3 Cargos"),
        new("u6", "Cargo on the third floor/crane", "Warehouse 17 - 3 Cargos"),
        new("u7", "Boiler building location marked on map", "Boiler building - 3 Cargos"),
        new("u8", "The boiler building", "Boiler building - 3 Cargos"),
        new("u9", "Cargo next to the showers", "Boiler building - 3 Cargos"),
    ];

    private static readonly Landmark[] Customs =
    [
        new("Warehouse 17", 100, 100),
        new("Warehouse 3", 300, 100),
        new("Boiler Room Basement (Co-op)", -200, 50),
        new("Dorm room 203 key", 0, -300),
    ];

    [Fact]
    public void Each_spot_gets_the_pictures_of_its_building_and_floor()
    {
        var objectives = new[]
        {
            new TaskObjective("mark", "Mark any of the special TerraGroup cargo boxes with an MS2000 Marker on Customs", "mark", false, 1, false, [], [], Zone),
            new TaskObjective("first", "Locate the first special TerraGroup cargo on Customs", "visit", true, 1, false, [], [], Zone),
        };
        var spots = new[]
        {
            new Spot("mark", 0, 105, 1, 98),     // Warehouse 17, ground floor
            new Spot("mark", 1, 98, 5, 103),     // second floor
            new Spot("mark", 2, 102, 9, 101),    // third floor
            new Spot("mark", 3, -195, 0, 55),    // boiler building
            new Spot("mark", 4, 500, 0, -400),   // nowhere named
            new Spot("first", 0, 99, 5.4, 99),   // Warehouse 17, second floor
        };

        var m = WikiParser.MatchSpots(objectives, Cargo, spots, Customs);

        Assert.Equal(new[] { 4, 3, 2 }, m["mark:0"]); // its floor, then the way in, then the map shot
        Assert.Equal(new[] { 5, 3, 2 }, m["mark:1"]);
        Assert.Equal(new[] { 6, 3, 2 }, m["mark:2"]);
        Assert.Equal(new[] { 8, 9, 7 }, m["mark:3"]); // "Boiler building" is the Boiler Room extract's building
        Assert.Equal(new[] { 1, 3, 4, 5, 6, 8 }, m["mark:4"]); // no named place near: the whole guide
        Assert.Equal(new[] { 5, 3, 2 }, m["first:0"]);
    }

    [Fact]
    public void A_place_named_in_one_caption_carries_on_to_the_next_pictures()
    {
        // Shaking Up the Teller: the room is named once, the next picture is the item in it.
        var images = new WikiImage[]
        {
            new("u0", "3 story dorms and room 203 marked on map", null),
            new("u1", "The bank case under the bed", null),
        };
        var objectives = new[]
        {
            new TaskObjective("find", "Locate and obtain the valuable item in dorm room 203 on Customs", "findQuestItem", false, 1, false, [], [], Zone),
            new TaskObjective("open", "Gain access to dorm room 214 on Customs", "visit", false, 1, false, [], [], Zone),
        };
        var spots = new[] { new Spot("find", 0, 2, 6, -298) };

        var m = WikiParser.MatchSpots(objectives, images, spots, Customs);

        Assert.Equal(new[] { 1, 0 }, m["find:0"]);
    }

    [Fact]
    public void Spawn_zones_and_the_extracts_they_can_use_come_from_the_game_data()
    {
        const string json = """
            {
              "exits": [
                { "Name": "UN Roadblock", "EntryPoints": "House" },
                { "Name": "un-sec", "EntryPoints": "House" },
                { "Name": "Outskirts", "EntryPoints": "Old Station" },
                { "Name": "South V-Ex", "EntryPoints": "House,Old Station" }
              ],
              "SpawnPointParams": [
                { "Infiltration": "House", "Sides": ["Pmc"], "Position": { "x": 10, "y": 1, "z": 20 } },
                { "Infiltration": "Old Station", "Sides": ["All"], "Position": { "x": -50, "y": 2, "z": 5 } },
                { "Infiltration": "", "Sides": ["Savage"], "Position": { "x": 0, "y": 0, "z": 0 } },
                { "Infiltration": "House", "Sides": ["Savage"], "Position": { "x": 1, "y": 0, "z": 1 } }
              ]
            }
            """;
        var names = new Dictionary<string, string> { ["un-sec"] = "Northern UN Roadblock", ["South V-Ex"] = "Bridge V-Ex" };
        using var doc = JsonDocument.Parse(json);

        var s = SpawnSides.Parse("woods", doc.RootElement, names.GetValueOrDefault, DateTimeOffset.Now);
        var m = SpawnSides.Match(["UN Roadblock", "Northern UN Roadblock", "Outskirts", "Bridge V-Ex", "Railway Bridge to Tarkov"], s.Exits);

        Assert.Equal(new[] { "House", "Old Station" }, s.Spawns.Select(x => x.Zone).ToArray()); // PMC spawns only
        Assert.Equal(new[] { "House" }, m["UN Roadblock"]);
        Assert.Equal(new[] { "House" }, m["Northern UN Roadblock"]);
        Assert.Equal(new[] { "Old Station" }, m["Outskirts"]);
        Assert.Equal(new[] { "House", "Old Station" }, m["Bridge V-Ex"]);
        Assert.Null(m["Railway Bridge to Tarkov"]); // not in the game data: unknown, not closed
    }

    [Fact]
    public void An_extract_name_one_character_off_still_matches_when_nothing_else_could()
    {
        SideExit Exit(string name, string zone) => new(name, name, [zone]);
        var exits = new[] { Exit("ZB-013", "Customs"), Exit("ZB-1011", "Customs"), Exit("Crossroads", "Boiler Tanks") };

        var m = SpawnSides.Match(["ZB-1013", "ZB-1011", "Crossroads", "ZB-0013"], exits);

        Assert.Equal(new[] { "Customs" }, m["ZB-1011"]);
        Assert.Null(m["ZB-0013"]);   // as close to ZB-013 as ZB-1013 is: neither is sure
        Assert.Null(m["ZB-1013"]);

        var m2 = SpawnSides.Match(["ZB-1013", "ZB-1011", "Crossroads"], exits);
        Assert.Equal(new[] { "Customs" }, m2["ZB-1013"]);
    }
}
