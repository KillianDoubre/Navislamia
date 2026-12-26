#nullable disable
using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Interfaces;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>NPC_ChipExchange.lua: lak against Luna Chips, ethereal stones poured into the character or sold.</summary>
public partial class NpcScriptTests
{
    private const int LunaChip = 690303;
    private const int ThousandChips = 690322;
    private const int SmallStone = 1100501;
    private const int HugeStone = 1100504;
    private const int Catalyst = 1100601;
    private const long FullStone = 100_000_000;

    private sealed class StoneItems : IItemMatchCatalog
    {
        public bool TryGetFields(long code, out ItemMatchFields fields)
        {
            fields = new ItemMatchFields((int)code, ItemGroup.Weapon, ItemType.EtherealStone, 0, ItemWearType.None)
                { Mix = ItemMixFields.Empty with { MaxEtherealDurability = code is >= 1100501 and <= 1100508 ? 300_000_000 : 0, Price = 130 } };
            return true;
        }
    }

    private static async Task<(Harness H, NpcScriptService Service, long[] Ids)> Stones(int lak, long stone,
        ICharacterRepositoryFactory repositories = null, IQuestService quests = null, params ItemEntity[] items)
    {
        var h = new Harness();
        h.Info.SpawnedNpcIdsByHandle[123] = LakTrader;
        h.Info.CharacterChaos = lak; h.Info.CharacterGold = 100; h.Info.EtherealStone = stone;
        await using (var db = new TelecasterContext(h.Options))
        {
            var character = await db.Characters.SingleAsync();
            character.Gold = 100; character.Chaos = lak; character.EtherealStoneDurability = (int)stone;
            foreach (var item in items) { item.CharacterId = character.Id; item.Idx = Array.IndexOf(items, item) + 1; db.Items.Add(item); }
            await db.SaveChangesAsync();
        }
        var codes = new[] { LunaChip, ThousandChips, SmallStone, HugeStone, Catalyst };
        var names = new AuctionCatalog(Options.Create(new AuctionCatalogOptions
            { Items = codes.Select(c => new AuctionItemRow { Code = c, NameId = c + 1, Name = "Item " + c }).ToList() }));
        var flags = A.Fake<IItemUseCatalog>();
        foreach (var code in new[] { LunaChip, ThousandChips, Catalyst }) A.CallTo(() => flags.UseFlags(code)).Returns(1 << 6);
        var service = new NpcScriptService(new NpcScriptCatalog(), repositories ?? new CharacterRepositoryFactory(h.Options),
            new CharacterGate(), new StoneItems(), names, quests, useCatalog: flags);
        return (h, service, items.Select(i => i.Id).ToArray());
    }

    private static ItemEntity Stone(int code, int durability) =>
        new() { ItemResourceId = code, Amount = 1, WearInfo = ItemWearType.None, EtherealDurability = durability };

    private static ItemEntity Pile(int code, long amount) =>
        new() { ItemResourceId = code, Amount = amount, WearInfo = ItemWearType.None };

    [Test]
    [NeedsOfficialScripts]
    public async Task The_chip_menu_quotes_250_rupees_a_lak_and_104_a_chip()
    {
        var (h, service, _) = await Stones(1000, 0);
        (await Run(h, service, "NPC_ChipExchange_contact()")).Dialog.Menu.Should()
            .Contain(m => m.Trigger == "ChipExchange_Exchange_Menu( 4, 1 )");
        var page = await Run(h, service, "ChipExchange_Exchange_Menu( 4, 1 )");
        page.Dialog.Text.Should().StartWith("@90401509").And.Contain("\v1000\v").And.EndWith("\v2403");
        page.Dialog.Menu.Select(m => m.Trigger).Should().Contain(new[]
            { "ChipExchange_Do_Exchange(4, 1, 1000, 250, 104)", "ChipExchange_Do_Exchange(4, 1, 250, 250, 104)" });
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_trainee_islands_trader_goes_through_two_more_pages()
    {
        var (h, service, _) = await Stones(1000, 0);
        h.Info.SpawnedNpcIdsByHandle[123] = 3023;
        (await Run(h, service, "ChipExchange_lak_to_chip()")).Dialog.Menu.Should().Contain(m => m.Trigger == "ChipExchange_chip_choice( 4 )");
        (await Run(h, service, "ChipExchange_chip_choice( 4 )")).Dialog.Menu.Should().Contain(m => m.Trigger == "ChipExchange_Exchange_Menu( 4, 1 )");
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task No_lak_offers_no_chip()
    {
        var (h, service, _) = await Stones(0, 0);
        (await Run(h, service, "ChipExchange_Exchange_Menu( 4, 1 )")).Dialog.Menu.Should()
            .NotContain(m => m.Trigger.StartsWith("ChipExchange_Do_Exchange"));
    }

    [TestCase(10, 24, 0)]
    [TestCase(416, 0, 1)] // exactly 1000: the script asks for a pile of none, which must not fail the exchange
    [TestCase(1000, 403, 2)]
    [NeedsOfficialScripts]
    public async Task Lak_buys_chips_by_bags_of_a_thousand(int lak, int chips, int bags)
    {
        var (h, service, _) = await Stones(5000, 0);
        await Run(h, service, $"ChipExchange_Do_Exchange(4, 1, {lak}, 250, 104)");
        var saved = await h.Reload();
        saved.Items.Where(i => i.ItemResourceId == LunaChip).Sum(i => i.Amount).Should().Be(chips);
        saved.Items.Where(i => i.ItemResourceId == ThousandChips).Sum(i => i.Amount).Should().Be(bags);
        saved.Items.Should().OnlyContain(i => i.Amount > 0);
        saved.Chaos.Should().Be(5000 - lak); h.Info.CharacterChaos.Should().Be(5000 - lak);
        h.Info.CharacterGold.Should().Be(100);
        h.Connection.Sent.Should().ContainEquivalentOf(GameCharacterPackets.BuildGoldUpdate(100, 5000 - lak));
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task No_amount_of_lak_loses_a_chip_to_the_scripts_division()
    {
        for (var lak = 417; lak <= 900; lak += 7)
        {
            var (h, service, _) = await Stones(lak, 0);
            await Run(h, service, $"ChipExchange_Do_Exchange(4, 1, {lak}, 250, 104)");
            (await h.Reload()).Items.Sum(i => i.Amount * (i.ItemResourceId == ThousandChips ? 1000 : 1))
                .Should().Be(lak * 250 / 104, "{0} lak were paid", lak);
        }
    }

    [Test]
    public async Task More_lak_than_carried_buys_nothing()
    {
        var (h, service, _) = await Stones(10, 0);
        await Run(h, service, "ChipExchange_Do_Exchange(4, 1, 1000, 250, 104)");
        h.Info.CharacterChaos.Should().Be(10);
        (await h.Reload()).Items.Should().BeEmpty();
    }

    [Test]
    public async Task With_the_lak_quest_ready_no_chip_is_given_and_nobody_is_punished()
    {
        var quests = A.Fake<IQuestService>();
        A.CallTo(() => quests.GetQuestLogAsync(A<Navislamia.Game.Network.Clients.GameClient>._)).Returns(QuestLogs.Of((1032, 2)));
        var (h, service, _) = await Stones(1000, 0, quests: quests);
        await Run(h, service, "ChipExchange_Do_Exchange(4, 1, 1000, 250, 104)");
        h.Info.CharacterChaos.Should().Be(1000); h.Info.ActiveBuffs.Should().BeEmpty();
        (await h.Reload()).Items.Should().BeEmpty();
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_stone_menus_name_each_kind_then_each_stone_with_its_charge()
    {
        var (h, service, ids) = await Stones(0, 0, items: new[] { Stone(SmallStone, 10_000_000), Stone(SmallStone, 25_000) });
        var kinds = await Run(h, service, "etherealExchange_select()");
        kinds.Dialog.Menu.Should().ContainSingle(m => m.Trigger == $"etherealExchange_stone_to_character({SmallStone})");
        var stones = await Run(h, service, $"etherealExchange_stone_to_character({SmallStone})");
        stones.Dialog.Menu.Should().Contain(m => m.Label == "Item 1100501(1000)" && m.Trigger == $"etherealExchange_calculator({ids[0]})");
        stones.Dialog.Menu.Should().Contain(m => m.Label == "Item 1100501(3)" && m.Trigger == $"etherealExchange_calculator({ids[1]})");
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task A_stone_is_poured_into_the_characters_and_sold_once_empty()
    {
        var (h, service, ids) = await Stones(0, 5_000_000, items: Stone(SmallStone, 10_000_000));
        await Run(h, service, $"etherealExchange_calculator({ids[0]})");
        var saved = await h.Reload();
        saved.EtherealStoneDurability.Should().Be(15_000_000); h.Info.EtherealStone.Should().Be(15_000_000);
        saved.Items.Should().BeEmpty();
        saved.Gold.Should().Be(100_100); h.Info.CharacterGold.Should().Be(100_100);
        h.Connection.Sent.Should().ContainEquivalentOf(GameStatPackets.BuildProperty(42, "ethereal_stone", 15_000_000));
        h.Connection.Sent.Should().ContainEquivalentOf(GameCharacterPackets.BuildDestroyItem((uint)ids[0]));

        // The menu is still open on the client: a second click finds no stone.
        await Run(h, service, $"etherealExchange_calculator({ids[0]})");
        h.Info.CharacterGold.Should().Be(100_100); h.Info.EtherealStone.Should().Be(15_000_000);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_characters_stone_stops_at_a_hundred_million_and_the_rest_stays_in_the_item()
    {
        var (h, service, ids) = await Stones(0, 40_000_000, items: Stone(HugeStone, 300_000_000));
        await Run(h, service, $"etherealExchange_calculator({ids[0]})");
        var saved = await h.Reload();
        saved.EtherealStoneDurability.Should().Be((int)FullStone);
        saved.Items.Single().EtherealDurability.Should().Be(240_000_000);
        h.Info.CharacterGold.Should().Be(100);
    }

    [Test]
    public async Task A_failed_save_keeps_the_stone_and_both_balances()
    {
        var real = (ICharacterRepository)null;
        var repositories = A.Fake<ICharacterRepositoryFactory>();
        var (h, service, ids) = await Stones(0, 5_000_000, repositories, null, Stone(SmallStone, 10_000_000));
        real = new CharacterRepositoryFactory(h.Options).Create();
        var failing = A.Fake<ICharacterRepository>(o => o.Wrapping(real));
        A.CallTo(() => failing.SaveChangesAsync()).Throws(new InvalidOperationException("database down"));
        A.CallTo(() => repositories.Create()).Returns(failing);
        await Run(h, service, $"etherealExchange_calculator({ids[0]})");
        h.Info.EtherealStone.Should().Be(5_000_000); h.Info.CharacterGold.Should().Be(100);
        (await h.Reload()).Items.Single().EtherealDurability.Should().Be(10_000_000);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task Empty_stones_and_every_pile_of_catalysts_are_sold_and_charged_stones_kept()
    {
        var (h, service, ids) = await Stones(0, 0, null, null, Stone(SmallStone, 9_999), Stone(SmallStone, 10_000),
            Stone(HugeStone, 0), Pile(Catalyst, 3), Pile(Catalyst, 4));
        var page = await Run(h, service, "Exchange_ethereal_and_accelerator_to_RP()");
        page.Dialog.Text.Should().Be("@91002074");
        var saved = await h.Reload();
        saved.Items.Should().ContainSingle().Which.Id.Should().Be(ids[1]);
        // 100 000 for the small stone, 10 for the other, 1 000 a catalyst.
        saved.Gold.Should().Be(100 + 100_000 + 10 + 7_000); h.Info.CharacterGold.Should().Be(saved.Gold);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task Nothing_to_sell_still_answers_the_page()
    {
        var (h, service, _) = await Stones(0, 0);
        (await Run(h, service, "Exchange_ethereal_and_accelerator_to_RP()")).Should().NotBeNull();
        h.Info.CharacterGold.Should().Be(100);
    }

    [Test]
    public async Task A_sale_above_the_gold_limit_keeps_the_items()
    {
        var (h, service, _) = await Stones(0, 0, null, null, Stone(SmallStone, 0));
        h.Info.CharacterGold = GoldRules.MaxCarried - 10;
        await Run(h, service, "Exchange_ethereal_and_accelerator_to_RP()");
        h.Info.CharacterGold.Should().Be(GoldRules.MaxCarried - 10);
        (await h.Reload()).Items.Should().ContainSingle();
    }

    [TestCase("sv('ethereal_stone', 100000001)")]
    [TestCase("sv('ethereal_stone', -1)")]
    public async Task The_characters_stone_stays_within_its_bounds(string script)
    {
        var (h, service, _) = await Stones(0, 7);
        await Run(h, service, script);
        h.Info.EtherealStone.Should().Be(7); (await h.Reload()).EtherealStoneDurability.Should().Be(7);
    }

    [Test]
    public async Task Chips_received_join_the_pile_already_carried()
    {
        var (h, service, _) = await Stones(1000, 0, items: new ItemEntity
            { ItemResourceId = LunaChip, Amount = 5, Level = 1, WearInfo = ItemWearType.None });
        (await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "insert_item(" + LunaChip + ", 2) insert_item(" + HugeStone + ", 1)"))
            .Should().BeNull("the trigger opens no page");
        var items = (await h.Reload()).Items;
        items.Should().HaveCount(2);
        items.Single(i => i.ItemResourceId == LunaChip).Amount.Should().Be(7);
    }
}
