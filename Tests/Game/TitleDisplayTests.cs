using System.Buffers.Binary;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>Titles as the players and the staff read them: names, effects, progress, grant and revoke.</summary>
[TestFixture]
public class TitleDisplayTests
{
    private static TitleResource Resource(int id, string name = "") => new(id, id, new short[] { 96 },
        new decimal[] { 512 }, new decimal[] { 40 }, false, "", "", Name: name);

    private static TitleCatalog Catalog(TitleConditionType[] types, TitleCondition[] conditions, params TitleResource[] titles) =>
        new(new ProgressionResources { Titles = titles, ConditionTypes = types, Conditions = conditions });

    [Test]
    public void A_label_is_the_client_name_with_its_id_or_the_id_alone()
    {
        var catalog = Catalog(Array.Empty<TitleConditionType>(), Array.Empty<TitleCondition>(),
            Resource(1, "Slayer of Vulcanus"), Resource(150));
        TitleTexts.Label(catalog, 1).Should().Be("Slayer of Vulcanus (1)");
        TitleTexts.Label(catalog, 150).Should().Be("Title 150");
        TitleTexts.Label(catalog, 9999).Should().Be("Title 9999");
        TitleTexts.Label(null, 7).Should().Be("Title 7");
    }

    [Test]
    public void Effects_read_like_the_stat_window()
    {
        TitleTexts.Effects(new[]
        {
            new StatEffect(StatTarget.Strength, 2, false), new StatEffect(StatTarget.Defence, 40, false),
            new StatEffect(StatTarget.AttackSpeed, -5, false), new StatEffect(StatTarget.MaxHp, 0.05f, true)
        }).Should().Be("Strength +2, P.Def +40, Atk Spd -5, Max HP +5%");
        TitleTexts.Effects(Array.Empty<StatEffect>()).Should().Be("no effect");
    }

    [Test]
    public void A_condition_says_what_to_do_and_how_far_along_it_is()
    {
        var types = new[]
        {
            new TitleConditionType(1, 9001, new[] { 100, 0, 0 }, true),
            new TitleConditionType(2, 1001, new[] { 2101, 0, 0 }, false),
            new TitleConditionType(3, 4002, new[] { 1005, 0, 0 }, true),
            new TitleConditionType(4, 8001, new[] { 1, 0, 0 }, true),
            new TitleConditionType(5, 2001, new[] { 601001, 0, 0 }, false),
            new TitleConditionType(6, 7001, new[] { 1201, 5, 0 }, true),
            new TitleConditionType(7, 3801, new[] { 2, 0, 0 }, true),
            new TitleConditionType(TitleEvents.MaxReachedLevel, 0, new[] { 8095, 0, 0 }, true),
            new TitleConditionType(TitleEvents.VulcanusCleared, 0, new[] { 29027, 0, 0 }, false),
            new TitleConditionType(TitleEvents.VulcanusEntered, 0, new[] { 80020000, 0, 0 }, true),
            new TitleConditionType(9002003, 0, new[] { 6492, 0, 0 }, true),
            new TitleConditionType(9002004, 0, new[] { 30000130, 0, 0 }, true)
        };
        var catalog = Catalog(types, Array.Empty<TitleCondition>(), Resource(1, "Slayer of Vulcanus"));
        var counters = new Dictionary<int, long> { [2] = 1, [5] = 9, [TitleEvents.MaxReachedLevel] = 39 };
        string Text(int type, long count) => TitleTexts.Condition(catalog, new TitleCondition(1, 0, type, count, true), counters);

        Text(1, 1).Should().Be("carry 1,000,000 gold 0/1");
        Text(2, 3).Should().Be("kill monster 2101 1/3");
        Text(3, 1).Should().Be("complete quest 1005 0/1");
        Text(4, 1).Should().Be("own Slayer of Vulcanus (1) 0/1");
        Text(5, 3).Should().Be("hold item 601001 3/3");
        Text(6, 1).Should().Be("learn skill 1201 to level 5 0/1");
        Text(7, 1).Should().Be("put 2 cards of one creature on the belt 0/1");
        Text(TitleEvents.MaxReachedLevel, 40).Should().Be("reach level 40 39/40");
        Text(TitleEvents.VulcanusCleared, 1000).Should().Be("clear Vulcanus 0/1000");
        Text(TitleEvents.VulcanusEntered, 1).Should().Be("enter Vulcanus 0/1");
        Text(9002003, 5000).Should().Be("exchange 5000 lak at once with a lak trader 0/5000");
        Text(9002004, 1).Should().Be("granted by the staff 0/1");
    }

    [Test]
    public void Progress_shows_the_group_closest_to_done()
    {
        var types = new[]
        {
            new TitleConditionType(1, 1001, new[] { 1, 0, 0 }, false), new TitleConditionType(2, 1001, new[] { 2, 0, 0 }, false),
            new TitleConditionType(3, 1001, new[] { 3, 0, 0 }, false)
        };
        var conditions = new[]
        {
            new TitleCondition(1, 0, 1, 2, true), new TitleCondition(1, 0, 2, 1, true), new TitleCondition(1, 1, 3, 5, true),
            new TitleCondition(1, 0, 1, 1, false)
        };
        var catalog = Catalog(types, conditions, Resource(1));
        TitleTexts.Progress(catalog, 1, new Dictionary<int, long> { [3] = 4 }).Should().Be("kill monster 3 4/5");
        TitleTexts.Progress(catalog, 1, new Dictionary<int, long> { [1] = 2 }).Should().Be("kill monster 1 2/2, kill monster 2 0/1");
    }

    private sealed class Harness
    {
        public required DbContextOptions<TelecasterContext> Options { get; init; }
        public required TitleService Service { get; init; }
        public required Navislamia.Game.Network.Clients.GameClient Client { get; init; }
        public required StorageTestHarness.FrameConnection Connection { get; init; }
        public Navislamia.Game.Network.Clients.ConnectionInfo Info => StorageTestHarness.Session(Client);
    }

    private static async Task<Harness> NewHarness(TitleConditionType[] types, TitleCondition[] conditions, params TitleResource[] titles)
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        var catalog = Catalog(types, conditions, titles);
        var stats = new StatService(StatCatalogTestFactory.Create(), A.Fake<IItemStatCatalog>(),
            A.Fake<ISkillPassiveCatalog>(), A.Fake<IStateCatalog>(), catalog);
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var info = StorageTestHarness.Session(client);
        // The handle is not the character id on purpose: the title state is the character's, found by name.
        info.CharacterHandle = 77; info.CharacterName = "Titles";
        info.CharacterJob = StatCatalogTestFactory.KnownJob; info.CharacterLevel = 5;
        await using (var db = new TelecasterContext(options))
        { db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Titles" }); await db.SaveChangesAsync(); }
        return new Harness
        {
            Options = options, Service = new TitleService(options, new CharacterGate(), catalog, stats),
            Client = client, Connection = connection
        };
    }

    private static List<(string Sender, byte Type, string Text)> Chat(StorageTestHarness.FrameConnection connection) =>
        connection.Sent.Where(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_CHAT)
            .Select(p => (Encoding.ASCII.GetString(p, 7, 21).TrimEnd('\0'), p[30],
                Encoding.ASCII.GetString(p, 31, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(28, 2)) - 1)))
            .ToList();

    [Test]
    public async Task Gold_titles_count_the_carried_gold_in_ten_thousands()
    {
        // StructTitleManager: nValue[0] <= gold / 10000, so 100 is a million (Millionaire itself asks 10000).
        var h = await NewHarness(new[] { new TitleConditionType(10, 9001, new[] { 100, 0, 0 }, true) },
            new[] { new TitleCondition(1, 0, 10, 1, true) }, Resource(1));
        h.Info.CharacterGold = 999_999;
        (await h.Service.GetSheetAsync(h.Client)).Owned.Should().BeEmpty();
        h.Info.CharacterGold = 1_000_000;
        (await h.Service.GetSheetAsync(h.Client)).Owned.Should().Equal(1);
    }

    [Test]
    public async Task An_acquired_title_is_announced_by_name_and_left_for_the_player_to_wear()
    {
        var h = await NewHarness(new[] { new TitleConditionType(10, 9001, new[] { 1, 0, 0 }, true) },
            new[] { new TitleCondition(1, 0, 10, 1, true) }, Resource(1, "Slayer of Vulcanus"));
        h.Info.CharacterGold = 10_000;
        await h.Service.RefreshAsync(h.Client);

        h.Info.MainTitleId.Should().Be(0, "onTitleAchieved only tells the player");
        h.Info.TitleEffects.Should().BeEmpty();
        await using (var db = new TelecasterContext(h.Options)) (await db.Characters.SingleAsync()).MainTitleId.Should().Be(0);
        Chat(h.Connection).Should().ContainSingle().Which.Should()
            .Be(("@SYSTEM", (byte)0x1E, "Title acquired: Slayer of Vulcanus (1). /title 1 to wear it."));
    }

    [Test]
    public async Task The_sheet_holds_owned_and_opened_titles_and_the_counters()
    {
        var h = await NewHarness(new[]
            {
                new TitleConditionType(10, 1001, new[] { 2101, 0, 0 }, false),
                new TitleConditionType(11, 9001, new[] { 1, 0, 0 }, true)
            },
            new[]
            {
                new TitleCondition(1, 0, 11, 1, true),
                new TitleCondition(2, 0, 11, 1, false), new TitleCondition(2, 0, 10, 3, true)
            }, Resource(1), Resource(2));
        h.Info.CharacterGold = 10_000;
        await h.Service.SetConditionAsync(h.Client, 10, 1);

        var sheet = await h.Service.GetSheetAsync(h.Client);
        sheet.Owned.Should().Equal(1);
        sheet.Opened.Should().BeEquivalentTo(new[] { 1, 2 });
        sheet.Counters[10].Should().Be(1);
    }

    [Test]
    public async Task Grant_gives_a_title_and_what_it_unlocks_and_revoke_takes_it_off()
    {
        var h = await NewHarness(new[]
            {
                new TitleConditionType(10, 4002, new[] { 1005, 0, 0 }, true),
                new TitleConditionType(12, 8001, new[] { 1, 0, 0 }, true)
            },
            new[] { new TitleCondition(1, 0, 10, 1, true), new TitleCondition(3, 0, 12, 1, true) },
            Resource(1, "Slayer of Vulcanus"), Resource(3, "Veteran"));

        (await h.Service.GrantAsync(h.Client, 1)).Should().Be(TitleChoice.Done);
        (await h.Service.GetSheetAsync(h.Client)).Owned.Should().Equal(1, 3);
        Chat(h.Connection).Select(c => c.Text).Should().Contain("Title acquired: Slayer of Vulcanus (1). /title 1 to wear it.");
        (await h.Service.GrantAsync(h.Client, 1)).Should().Be(TitleChoice.AlreadyOwned);
        (await h.Service.GrantAsync(h.Client, 999)).Should().Be(TitleChoice.Failed);

        (await h.Service.ChooseMainAsync(h.Client, 1)).Should().Be(TitleChoice.Done);
        (await h.Service.ChooseSubAsync(h.Client, 0, 3)).Should().Be(TitleChoice.Done);
        h.Info.TitleEffects.Should().NotBeEmpty();

        (await h.Service.RevokeAsync(h.Client, 1)).Should().Be(TitleChoice.Done);
        h.Info.MainTitleId.Should().Be(0);
        h.Info.SubTitleIds.Should().Equal(3, 0, 0, 0, 0);
        (await h.Service.RevokeAsync(h.Client, 3)).Should().Be(TitleChoice.Done);
        h.Info.SubTitleIds.Should().Equal(0, 0, 0, 0, 0);
        h.Info.TitleEffects.Should().BeEmpty();
        (await h.Service.RevokeAsync(h.Client, 1)).Should().Be(TitleChoice.NotOwned);
        await using var db = new TelecasterContext(h.Options);
        (await db.CharacterTitleStates.SingleAsync()).OwnedTitleIds.Should().BeEmpty();
        (await db.Characters.SingleAsync()).MainTitleId.Should().Be(0);
    }

    [Test]
    public void Lua_updates_a_title_condition_by_its_official_name()
    {
        // CaptainHerlockServer.cpp:932 registers update_title_condition (SCRIPT_UpdateTitleCondition).
        var scripts = new Navislamia.Game.Scripting.ScriptService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Navislamia.Game.Scripting.ScriptService>.Instance);
        var updates = new List<(int, long)>();
        var context = new Navislamia.Game.Scripting.QuestScriptContext
        {
            PlayerHandle = 1,
            SetTitleCondition = (id, count) => { updates.Add((id, count)); return true; }
        };
        scripts.RunQuestScript("assert(update_title_condition(9002001, 1)==1)", context).Should().Be(1);
        updates.Should().Equal((9002001, 1L));
    }
}
