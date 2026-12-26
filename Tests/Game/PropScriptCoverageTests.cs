#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Props;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class PropScriptCoverageTests
{
    private static FieldPropOptions Props()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "DevConsole", "field-props.73.json")));
        return json.RootElement.GetProperty("FieldPropCatalog").Deserialize<FieldPropOptions>();
    }

    /// <summary>
    /// A prop whose script nobody runs answers a use with nothing: that is how the donation altar, the dungeon stones, the
    /// secret dungeons' exits and the siege posts stayed dead.
    /// </summary>
    [Test]
    [NeedsOfficialScripts]
    public void Every_script_of_a_standing_prop_is_carried_out()
    {
        var options = Props();
        var scripts = new NpcScriptCatalog();
        var catalog = new FieldPropCatalog(Microsoft.Extensions.Options.Options.Create(options));
        var dead = new List<string>();
        foreach (var id in options.Spawns.Select(s => s.PropId).Distinct())
        {
            var source = options.Templates.Single(t => t.Id == id);
            // "1" (1026) is no script.
            if (source.Script is null or "" or "1" && string.IsNullOrWhiteSpace(source.LuaScript)) continue;
            if (catalog.Instances.All(i => i.PropId != id)) continue; // not placed in this country
            catalog.TryGetTemplate(id, out var template).Should().BeTrue();
            var lua = template.RulesOrNone.LuaScript;
            if (template.Action.Kind != PropActionKind.None) continue;
            if (!string.IsNullOrWhiteSpace(lua) && scripts.Handles(lua.Split('(')[0].Trim())) continue;
            dead.Add($"{id}: {source.Script} / {source.LuaScript}");
        }

        string.Join("\n", dead).Should().BeEmpty();
    }

    [TestCase(130881, false, 0, false)]
    [TestCase(130881, true, 0, true)]
    [TestCase(130883, false, 1, false)]
    [TestCase(130883, false, 2, true)]
    [TestCase(130883, false, 255, true)]
    [NeedsOfficialScripts]
    public async Task The_two_judged_gates_open_for_the_crystal_or_the_quest(int prop, bool crystal, int progress, bool opens)
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new TelecasterContext(options))
        {
            var items = new List<ItemEntity>();
            if (crystal) items.Add(new ItemEntity { ItemResourceId = 1000077, Amount = 1, Idx = 1 });
            db.Characters.Add(new CharacterEntity { CharacterName = "Ana", Items = items, FlagList = Array.Empty<string>() });
            await db.SaveChangesAsync();
        }

        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var info = StorageTestHarness.Session(client);
        info.CharacterName = "Ana"; info.CharacterHandle = 42; info.CharacterLevel = 100; info.Layer = 3;
        var warp = A.Fake<IWarpService>();
        var quests = A.Fake<IQuestService>();
        A.CallTo(() => quests.GetQuestLogAsync(client)).Returns(QuestLogs.Of((1247, progress)));
        var service = new NpcScriptService(new NpcScriptCatalog(), new CharacterRepositoryFactory(options), new CharacterGate(),
            A.Fake<IItemMatchCatalog>(), A.Fake<Navislamia.Game.Services.Auction.IAuctionCatalog>(), quests: quests, warp: warp);

        await service.RunPropScriptAsync(client, $"warp_gate({prop})");

        var (x, y) = prop == 130881 ? (190072f, 34171f) : (190018f, 37865f);
        A.CallTo(() => warp.Warp(client, A<float>.That.Matches(v => v >= x && v <= x + 10),
            A<float>.That.Matches(v => v >= y && v <= y + 10), 3)).MustHaveHappened(opens ? 1 : 0, Times.Exactly);
        connection.Sent.Any(p => Encoding.ASCII.GetString(p).Contains("@1233")).Should().Be(!opens);
    }
}
