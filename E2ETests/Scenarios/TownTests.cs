using System.Text.RegularExpressions;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The people of the towns whose official script takes gold, lak or things: blacksmith, lak trader, market guide.</summary>
public sealed class TownTests : Scenario
{
    private const int Blacksmith = 1003, LakTrader = 1015, Guide = 11124;
    private const int Sword = 101201, Blade = 2011775;
    private static readonly (int X, int Y) Forge = (8014, 6214), LakShop = (7132, 7013);

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_blacksmith_raises_the_level_of_a_worn_item_for_its_price()
    {
        var player = await EnterAsync(Armed(Sword) with { Gold = 100_000 });
        var sword = player.Item(Sword);

        var (order, cost) = await QuoteAsync(player, sword);
        cost.Should().Be(6_000, "a fifth of 30 200, by hundreds");
        player.Choose(order);
        await player.UntilAsync(() => player.Item(Sword).Level == 2 && player.Gold == 94_000, "the second level");

        // The next one is dearer.
        (order, cost) = await QuoteAsync(player, sword);
        cost.Should().BeGreaterThan(6_000);
        var paid = player.Gold - cost;
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(3001, Said(order)), 8));
        await player.SettleAsync();
        (player.Item(Sword).Level, player.Gold).Should().Be((3, paid), "one order, one level");

        await player.ReconnectAsync();
        (player.Item(Sword).Level, player.Gold).Should().Be((3, paid));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_blacksmith_works_neither_for_nothing_nor_past_the_last_level()
    {
        var players = await EnterAsync(Armed(Sword) with { Gold = 5_999 }, Armed(Sword, i => i.Level = 10) with { Gold = 1_000_000 });

        var (order, _) = await QuoteAsync(players[0], players[0].Item(Sword));
        await players[0].ChooseForPageAsync(order);
        (players[0].Item(Sword).Level, players[0].Gold).Should().Be((1, 5_999));

        await players[1].TalkAsync(Blacksmith);
        var page = await players[1].ChooseForPageAsync($"ItemLevelUp_Deva_check( {players[1].Item(Sword).Handle} )");
        page.Menu.Should().NotContain(m => m.Trigger.StartsWith("ItemLevelUp_Deva("), "ten levels at most");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_blacksmith_mends_what_is_worn()
    {
        var players = await EnterAsync(Armed(Blade, i => i.EtherealDurability = 500_000) with { Gold = 1_000 },
            Armed(Blade, i => i.EtherealDurability = 500_000) with { Gold = 296 });

        foreach (var player in players)
        {
            (await player.TalkAsync(Blacksmith)).Offers("max_item_durability()").Should().BeTrue();
            player.Mark();
            player.Choose("max_item_durability()");
            await player.LineAsync("@SCRIPT", "");
            await player.SettleAsync();
        }

        // 33 points at 3 to the power of its rank.
        (players[0].Item(Blade).Durability, players[0].Gold).Should().Be((830_000, 1_000 - 297));
        (players[1].Item(Blade).Durability, players[1].Gold).Should().Be((500_000, 296));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Lak_is_changed_into_rupees_once()
    {
        var player = await EnterAsync(new Setup { At = LakShop, Gold = 1_000, Character = c => c.Chaos = 6_000 });
        player.Properties["chaos"].Should().Be(6_000);

        (await player.TalkAsync(LakTrader)).Offers("ChipExchange_lak_to_RP()").Should().BeTrue();
        var page = await player.ChooseForPageAsync("ChipExchange_lak_to_RP()");
        var order = page.Menu.Single(m => m.Trigger.StartsWith("ChipExchange_RP_num(6000,")).Trigger;
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(3001, Said(order)), 8));

        await player.UntilAsync(() => player.Properties["chaos"] == 0 && player.Gold == 1_501_000, "250 rupees each");
        await player.ReconnectAsync();
        (player.Properties["chaos"], player.Gold).Should().Be((0, 1_501_000));
    }

    [Test]
    public async Task An_order_of_the_lak_trader_cannot_be_rewritten()
    {
        var player = await EnterAsync(new Setup { At = LakShop, Character = c => c.Chaos = 10 });
        await player.TalkAsync(LakTrader);
        await player.ChooseForPageAsync("ChipExchange_lak_to_RP()");

        foreach (var forged in new[] { "ChipExchange_RP_num( 10, 25000 )", "ChipExchange_RP_num( 100000, 250 )", "ChipExchange_RP_num( -100000, 250 )" })
            player.Send(3001, Said(forged));
        await player.SettleAsync();

        (player.Properties["chaos"], player.Gold).Should().Be((10, 0));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_guide_leads_to_the_flea_market_and_back()
    {
        var player = await EnterAsync(new Setup { At = (6464, 6881) });
        (await player.TalkAsync(Guide)).Offers("warp_to_market()").Should().BeTrue();

        player.Mark();
        player.Choose("warp_to_market()");
        var there = await player.ExpectAsync(12, what: "the market");
        there.F32(7).Should().BeInRange(200_800, 202_400);
        // Props only: the player of another scenario may stand at the market too.
        int Gate() => player.World.Values.Where(o => o.Kind == Seen.PropKind).Select(Player.ResourceOf)
            .FirstOrDefault(id => id is 140151 or 140152 or 140153);
        await player.UntilAsync(() => Gate() != 0, "one of the three gates of the market");

        // Each gate leads back to where one came from, not to a town.
        var gate = Gate();
        await DungeonTests.UseAsync(player, gate);
        var back = await player.ExpectAsync(12, what: "the way back");
        back.F32(7).Should().BeApproximately(6464, 60);
        back.F32(11).Should().BeApproximately(6881, 60);
    }

    // ------------------------------------------------------------------------------------------------- the gestures

    /// <summary>The text of a dialog choice, with its length in front.</summary>
    private static byte[] Said(string trigger) =>
        BitConverter.GetBytes((ushort)trigger.Length).Concat(System.Text.Encoding.ASCII.GetBytes(trigger)).ToArray();

    private static async Task<(string Order, long Cost)> QuoteAsync(Player player, BagItem item)
    {
        await player.TalkAsync(Blacksmith);
        var page = await player.ChooseForPageAsync($"ItemLevelUp_Deva_check( {item.Handle} )");
        page.Menu.Should().Contain(m => m.Trigger.StartsWith("ItemLevelUp_Deva("), $"the page is {page.Text}");
        var order = page.Menu.Single(m => m.Trigger.StartsWith("ItemLevelUp_Deva(")).Trigger;
        return (order, long.Parse(Regex.Match(order, @", (\d+) \)").Groups[1].Value));
    }

    private static Setup Armed(int code, Action<ItemEntity>? shape = null) => new()
    {
        At = Forge,
        Character = c =>
        {
            c.Lv = 20;
            foreach (var old in c.Items!.Where(i => i.WearInfo == ItemWearType.Weapon).ToArray()) c.Items!.Remove(old);
            var item = Player.NewItem(c, code);
            item.WearInfo = ItemWearType.Weapon;
            shape?.Invoke(item);
            c.Items!.Add(item);
        }
    };
}
