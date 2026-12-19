using RaidDesk.Logs;

namespace RaidDesk.Tests;

public class GameKeysTests
{
    [Fact]
    public void Reads_the_screenshot_key_from_Tarkovs_control_settings()
    {
        const string json = """
            {"Version": 4, "keyBindings": [
              {"keyName": "Map", "variants": [{"keyCode": ["M"]}, {"keyCode": []}], "pressType": "Release"},
              {"keyName": "MakeScreenshot", "variants": [{"keyCode": ["SysReq"]}, {"keyCode": ["Insert"]}], "pressType": "Press"}
            ]}
            """;

        Assert.Equal(["Print Screen", "Insert"], GameKeys.Parse(json, "MakeScreenshot"));
        Assert.Empty(GameKeys.Parse(json, "NotThere"));
        Assert.Equal("Num 5", GameKeys.Friendly("Keypad5"));
        Assert.Equal("3", GameKeys.Friendly("Alpha3"));
    }
}
