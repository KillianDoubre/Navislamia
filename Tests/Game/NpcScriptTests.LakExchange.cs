#nullable disable
using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Progression;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>NPC_ChipExchange.lua: lak against rupees, at 250 each.</summary>
public partial class NpcScriptTests
{
    private const uint LakTrader = 1015;
    private const string AllMenu = "ChipExchange_lak_to_RP()";

    private static (Harness H, NpcScriptService Service, ITitleService Titles, IQuestService Quests) Trader(int lak, long gold = 0)
    {
        var h = new Harness();
        h.Info.SpawnedNpcIdsByHandle[123] = LakTrader;
        h.Info.CharacterGold = gold; h.Info.CharacterChaos = lak;
        var titles = A.Fake<ITitleService>(); var quests = A.Fake<IQuestService>();
        A.CallTo(() => quests.GetQuestLogAsync(A<Navislamia.Game.Network.Clients.GameClient>._)).Returns(QuestLog.None);
        var service = new NpcScriptService(new NpcScriptCatalog(), new CharacterRepositoryFactory(h.Options), new CharacterGate(),
            new Items(), new AuctionCatalog(Options.Create(new AuctionCatalogOptions())), quests, titles: titles);
        return (h, service, titles, quests);
    }

    private static Task<NpcScriptPage> Run(Harness h, NpcScriptService service, string trigger) =>
        service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, trigger);

    [TestCase("NPC_ChipExchange_contact()")]
    [TestCase("NPC_ChipExchange_beginner_contact()")]
    [NeedsOfficialScripts]
    public async Task The_lak_trader_offers_the_exchange(string contact)
    {
        var (h, service, _, _) = Trader(10);
        (await Run(h, service, contact)).Dialog.Menu.Should().Contain(m => m.Trigger == AllMenu);
    }

    [TestCase("NPC_ChipExchange_contact()")]
    [TestCase("NPC_ChipExchange_beginner_contact()")]
    [NeedsOfficialScripts]
    public async Task The_lak_quest_is_handed_in_before_any_exchange(string contact)
    {
        var (h, service, _, quests) = Trader(1);
        A.CallTo(() => quests.GetQuestLogAsync(h.Client)).Returns(QuestLogs.Of((1032, 2)));
        var page = await Run(h, service, contact);
        page.Dialog.Text.Should().Be("@90302324");
        page.Dialog.Menu.Should().NotContain(m => m.Trigger == AllMenu);
    }

    [TestCase(0, "250")]
    [TestCase(69, "275")]
    [TestCase(70, "300")]
    [NeedsOfficialScripts]
    public async Task The_menu_quotes_the_rate_of_the_main_title(int title, string rate)
    {
        var (h, service, _, _) = Trader(6000);
        h.Info.MainTitleId = title;
        var page = await Run(h, service, AllMenu);
        page.Dialog.Menu.Select(m => m.Trigger).Should().Contain(new[]
            { $"ChipExchange_RP_num(6000, {rate})", $"ChipExchange_RP_num(5000, {rate})" });
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task No_lak_offers_no_amount()
    {
        var (h, service, _, _) = Trader(0);
        (await Run(h, service, AllMenu)).Dialog.Menu.Should().NotContain(m => m.Trigger.StartsWith("ChipExchange_RP_num"));
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task An_exchange_moves_both_balances_saves_them_and_counts_for_the_title()
    {
        var (h, service, titles, _) = Trader(6000, gold: 100);
        await Run(h, service, "ChipExchange_RP_num(5000, 250)");

        h.Info.CharacterChaos.Should().Be(1000);
        h.Info.CharacterGold.Should().Be(1_250_100);
        var saved = await h.Reload();
        saved.Gold.Should().Be(1_250_100); saved.Chaos.Should().Be(1000);
        h.Connection.Sent.Should().ContainEquivalentOf(GameCharacterPackets.BuildGoldUpdate(1_250_100, 1000));
        A.CallTo(() => titles.SetConditionAsync(h.Client, 9002003, 5000)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task An_exchange_above_the_gold_limit_changes_nothing()
    {
        var (h, service, titles, _) = Trader(6000, gold: GoldRules.MaxCarried - 10);
        await Run(h, service, "ChipExchange_RP_num(5000, 250)");
        h.Info.CharacterChaos.Should().Be(6000);
        h.Info.CharacterGold.Should().Be(GoldRules.MaxCarried - 10);
        A.CallTo(() => titles.SetConditionAsync(A<Navislamia.Game.Network.Clients.GameClient>._, A<int>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_failed_save_gives_both_balances_back()
    {
        var (h, _, titles, _) = Trader(6000, gold: 100);
        var real = new CharacterRepositoryFactory(h.Options).Create();
        var failing = A.Fake<ICharacterRepository>(o => o.Wrapping(real));
        A.CallTo(() => failing.SaveChangesAsync()).Throws(new InvalidOperationException("database down"));
        var repositories = A.Fake<ICharacterRepositoryFactory>();
        A.CallTo(() => repositories.Create()).Returns(failing);
        var service = new NpcScriptService(new NpcScriptCatalog(), repositories, new CharacterGate(),
            new Items(), new AuctionCatalog(Options.Create(new AuctionCatalogOptions())), titles: titles);
        await Run(h, service, "ChipExchange_RP_num(5000, 250)");
        h.Info.CharacterChaos.Should().Be(6000); h.Info.CharacterGold.Should().Be(100);
        A.CallTo(() => titles.SetConditionAsync(A<Navislamia.Game.Network.Clients.GameClient>._, A<int>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task With_the_lak_quest_ready_the_exchange_is_refused_without_the_anti_bot_punishment()
    {
        var (h, service, titles, quests) = Trader(6000);
        A.CallTo(() => quests.GetQuestLogAsync(h.Client)).Returns(QuestLogs.Of((1032, 2)));
        await Run(h, service, "ChipExchange_RP_num(5000, 250)");
        h.Info.CharacterChaos.Should().Be(6000); h.Info.CharacterGold.Should().Be(0);
        h.Info.ActiveBuffs.Should().BeEmpty();
        A.CallTo(() => titles.SetConditionAsync(A<Navislamia.Game.Network.Clients.GameClient>._, A<int>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_script_never_gives_lak()
    {
        var (h, service, _, _) = Trader(10);
        await Run(h, service, "sv('chaos', 5000)");
        h.Info.CharacterChaos.Should().Be(10);
    }
}
