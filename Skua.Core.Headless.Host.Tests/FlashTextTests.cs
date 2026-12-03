using Skua.Core.Headless.Flash;
using Skua.Core.Headless.Tests.Fakes;
using Skua.Core.Interfaces;
using System.Text.Json.Nodes;

namespace Skua.Core.Headless.Host.Tests;

/// <summary>
/// The text the bridge returns is what skua.swf returns through Flash: <c>JSON.stringify</c> of the game's values, with
/// the game's strings as the server sent them.
/// </summary>
/// <remarks>
/// <para>Under Flash, ExternalInterface carries a return value as XML (<c>&lt;string&gt;...&lt;/string&gt;</c>):
/// Flash escapes the text and the Windows FlashUtil's <c>XElement.Parse(...).Value</c> unescapes it once, so the
/// script gets the stringified text unchanged. Names with "&amp;amp;" (which Skua's LoadoutService and some scripts
/// undo with <c>Replace("&amp;amp;", "&amp;")</c>) are the game server's own data: the community QuestData.json, dumped
/// through Flash, holds both "Crag &amp;amp; Bamboozle" (quests 556, 600, 869) and "Crag &amp; Bamboozle" (592, 602,
/// 609) for the same item, and "Tacos &amp;gt; Pizza". A bridge that escaped would turn the plain ones into
/// "&amp;amp;" too; one that decoded would lose the "&amp;amp;" scripts compare against. Neither is done.</para>
/// <para>AS3's <c>JSON.stringify</c> (ES5 Quote) escapes only <c>"</c>, <c>\</c> and control characters; it leaves
/// <c>&amp; ' &lt; &gt;</c>, <c>+</c> and non-ASCII as they are. System.Text.Json's default writer escapes all of
/// those (<c>&</c>, <c>'</c>, <c>Ä</c>...), so raw-text comparisons (<c>GetGameObject(path) ==
/// "\"Bank\""</c>, <c>.Contains("Dragon's")</c>) would differ from Flash.</para>
/// </remarks>
public sealed class FlashTextTests : IAsyncLifetime
{
    private static readonly string s_data = Path.Combine(Path.GetTempPath(), "skua-headless-flashtext-" + Environment.ProcessId);
    private FakeWorld _world = null!;
    private HeadlessSkuaSession _session = null!;

    public Task InitializeAsync()
    {
        _world = new FakeWorld();
        _session = HeadlessSkuaSession.Create(new HeadlessSkuaOptions
        {
            DataDirectory = s_data,
            WebApi = _world.Api,
            Game = new HeadlessGameOptions { Session = _world.SessionOptions, Client = new() { MapLoadTime = TimeSpan.FromMilliseconds(50) } },
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _session.DisposeAsync();
        await _world.DisposeAsync();
    }

    private static JsonObject Item(int id, string name, int charItemId) => new()
    {
        ["ItemID"] = id, ["CharItemID"] = charItemId, ["sName"] = name, ["sDesc"] = "d", ["sType"] = "Item", ["sES"] = "None",
        ["iQty"] = 1, ["iStk"] = 99, ["bCoins"] = 0, ["bUpg"] = 0, ["bTemp"] = 0, ["bEquip"] = 0, ["sFile"] = "", ["sLink"] = "", ["sMeta"] = "",
    };

    private const string Encoded = "Crag &amp; Bamboozle";
    private const string Plain = "Crag & Bamboozle";
    private const string Awkward = "Dragon's <Bane> + Ärger ✓ 😀";

    [Fact]
    public async Task StringsReachScriptsAsTheServerSentThemAndTheTextIsAs3s()
    {
        _world.Server.ExtraInventoryItems.Add(Item(5001, Encoded, 7001));
        _world.Server.ExtraInventoryItems.Add(Item(5002, Plain, 7002));
        _world.Server.ExtraInventoryItems.Add(Item(5003, Awkward, 7003));
        _world.Server.ExtraInventoryItems.Add(Item(5004, "quote \" back \\ tab \t nl \n bell \u0007 sep \u2028", 7004));
        Assert.True(await _session.LoginAsync(FakeWorld.User, FakeWorld.Pass, "Sandbox"));
        FakeAqwServer.Session server = _world.Server.LastSession!;
        server.Bank.Add(Item(6001, Encoded + " Bank", 8001));
        server.Bank.Add(Item(6002, Awkward + " Bank", 8002));
        await _session.Game.Session.LoadBankAsync();
        IScriptInterface bot = _session.Bot;
        IFlashUtil flash = _session.Flash;

        // The raw text: AS3's JSON.stringify.
        string items = flash.GetGameObject(HeadlessFlashUtil.InventoryItemsPath)!;
        Assert.Contains("\"sName\":\"Crag &amp; Bamboozle\"", items);
        Assert.Contains("\"sName\":\"Crag & Bamboozle\"", items);
        Assert.Contains("\"sName\":\"Dragon's <Bane> + Ärger ✓ 😀\"", items);
        Assert.Contains("\"sName\":\"quote \\\" back \\\\ tab \\t nl \\n bell \\u0007 sep \u2028\"", items);
        Assert.DoesNotContain("\\u0026", items);
        string bank = flash.GetGameObject(HeadlessFlashUtil.BankItemsPath)!;
        Assert.Contains("\"sName\":\"Crag &amp; Bamboozle Bank\"", bank);
        Assert.Contains("\"sName\":\"Dragon's <Bane> + Ärger ✓ 😀 Bank\"", bank);
        Assert.Equal("\"Dragon's <Bane> + Ärger ✓ 😀\"", flash.GetGameObject($"world.myAvatar.items.{IndexOf(items, 5003)}.sName"));
        Assert.Equal("\"Crag &amp; Bamboozle\"", flash.GetGameObject($"world.myAvatar.items.{IndexOf(items, 5001)}.sName"));

        // Typed reads and the shared item-list snapshots: names exactly as sent, so both forms are found as on Windows.
        Assert.True(bot.Inventory.Contains(Encoded));
        Assert.True(bot.Inventory.Contains(Plain));
        Assert.True(bot.Inventory.Contains(Awkward));
        Assert.Equal(5001, bot.Inventory.GetItem(Encoded)!.ID);
        Assert.Equal(5002, bot.Inventory.GetItem(Plain)!.ID);
        Assert.True(bot.Bank.Contains(Encoded + " Bank"));
        Assert.False(bot.Bank.Contains(Plain + " Bank"));   // the server sent only the encoded name: Flash would not find it either
        Assert.Equal(Awkward + " Bank", bot.Bank.GetItem(6002)!.Name);
        // LoadoutService's comparison (Replace("&amp;", "&")) finds both inventory items by the plain name.
        Assert.Equal(2, bot.Inventory.Items.Count(i => i.Name.Replace("&amp;", "&").Equals(Plain, StringComparison.OrdinalIgnoreCase)));
    }

    private static int IndexOf(string itemsJson, int itemId)
    {
        JsonArray array = JsonNode.Parse(itemsJson)!.AsArray();
        for (int i = 0; i < array.Count; i++)
        {
            if ((int)array[i]!["ItemID"]! == itemId)
                return i;
        }
        return -1;
    }

    [Theory]
    [InlineData("5", "5")]
    [InlineData("5.0", "5")]
    [InlineData("-0.0", "0")]
    [InlineData("1.5", "1.5")]
    [InlineData("1e21", "1e+21")]
    [InlineData("1e20", "100000000000000000000")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("1.5e-7", "1.5e-7")]
    [InlineData("123456789012", "123456789012")]
    public void NumbersAreWrittenAsAs3WritesThem(string json, string expected)
    {
        Assert.Equal(expected, JsonUtil.ToJson(JsonNode.Parse(json)));
        Assert.Equal("[" + expected + ",true,null,{\"a\":\"&\"}]", JsonUtil.ToJson(JsonNode.Parse("[" + json + ",true,null,{\"a\":\"&\"}]")));
    }
}
