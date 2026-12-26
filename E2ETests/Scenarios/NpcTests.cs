namespace Navislamia.E2ETests.Scenarios;

/// <summary>Merchants, teleporters and dialogs.</summary>
public sealed class NpcTests : Scenario
{
    private const int Potion = 602001, ReturnScroll = 603001;

    [Test]
    public async Task Buying_and_selling_at_a_merchant()
    {
        var player = await EnterAsync(new Setup { At = (8306, 6850), Gold = 10_000 });
        var goods = await OpenShopAsync(player, 1007, "open_market( 'flat_sum_deva_etc' )");
        goods.Should().ContainKey(Potion);

        (await player.AskAsync(251, Potion, (ushort)5)).Should().Be(ResultCode.Success);
        var paid = goods[Potion] * 5;
        await player.UntilAsync(() => player.Gold == 10_000 - paid && player.CountOf(Potion) == 5, "the purchase");

        (await player.AskAsync(252, player.Item(Potion).Handle, (ushort)2)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.CountOf(Potion) == 3 && player.Gold > 10_000 - paid, "the sale");
        player.Gold.Should().BeLessThanOrEqualTo(10_000 - paid + goods[Potion] * 2, "a merchant never pays more than it sells for");
    }

    [Test]
    public async Task A_purchase_without_the_money_or_out_of_the_shop_is_refused()
    {
        var player = await EnterAsync(new Setup { At = (8306, 6850), Gold = 10 });
        (await player.AskAsync(251, Potion, (ushort)1)).Should().NotBe(ResultCode.Success, "no shop is open");

        await OpenShopAsync(player, 1007, "open_market( 'flat_sum_deva_etc' )");
        (await player.AskAsync(251, Potion, (ushort)5)).Should().Be(ResultCode.NotEnoughMoney);
        // Not on this shelf: the official server answers nothing either.
        player.Send(251, 101401, (ushort)1);
        await Task.Delay(500);

        (player.Gold, player.CountOf(Potion)).Should().Be((10, 0));
    }

    [Test]
    public async Task Weapons_are_sold_one_at_a_time()
    {
        const int sword = 101101;
        var player = await EnterAsync(new Setup { At = (8341, 6530), Gold = 10_000 });
        var goods = await OpenShopAsync(player, 1013, "open_market( 'flat_sum_deva_weapon' )");
        var before = player.CountOf(sword);

        (await player.AskAsync(251, sword, (ushort)5)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.Gold == 10_000 - goods[sword], "the price of one sword");
        player.CountOf(sword).Should().Be(before + 1);
    }

    [Test]
    public async Task A_trigger_that_was_never_offered_does_nothing()
    {
        var player = await EnterAsync(new Setup { At = (8306, 6850), Gold = 10 });
        await player.TalkAsync(1007);

        player.Choose("RunTeleport( 0 ,122934 , 138140 )");
        await player.ExpectNothingAsync(12);
        player.Choose("open_storage()");
        await player.ExpectNothingAsync(211);
    }

    [Test]
    public async Task The_teleporter_binds_the_return_point_and_the_scroll_goes_back_to_it()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (6546, 6900), Items = new[] { (ReturnScroll, 2L) } });
        (await player.TalkAsync(1005)).Offers("Binding_Deva_001()").Should().BeTrue();
        player.Choose("Binding_Deva_001()");
        await player.LineAsync("@SCRIPT");
        await player.WarpAsync(164474, 52932);

        player.Mark();
        (await player.UseAsync(player.Item(ReturnScroll))).Should().Be(ResultCode.Success);
        var warp = await player.ExpectAsync(12, timeout: TimeSpan.FromSeconds(15), what: "the return");

        warp.F32(7).Should().BeInRange(6000, 9500);
        warp.F32(11).Should().BeInRange(5500, 8800);
        await player.UntilAsync(() => player.CountOf(ReturnScroll) == 1, "the scroll spent");
    }

    [Test]
    public async Task The_teleporter_of_the_island_opens_the_town_to_who_has_a_job()
    {
        const int teleporter = 3005;
        const string town = "RunTeleport_Begin_TO_City( 10 , 6625 , 6980 )", bind = "Binding_Beginner_001()";
        var player = await EnterAsync(new Setup { Admin = true, At = (172132, 52042), Gold = 10, Items = new[] { (ReturnScroll, 1L) } });

        var page = await player.TalkAsync(teleporter);
        (page.Offers(bind), page.Offers(town), page.Menu.Any(m => m.Trigger.Contains("175711"))).Should().Be((true, false, false));
        player.Mark();
        player.Choose(town);
        await player.ExpectNothingAsync(12, what: "a trip that was not offered");
        await player.TalkAsync(teleporter);
        player.Choose(bind);
        await player.LineAsync("@SCRIPT");
        await player.WarpAsync(116799, 58205);
        player.Mark();
        (await player.UseAsync(player.Item(ReturnScroll))).Should().Be(ResultCode.Success);
        var back = await player.ExpectAsync(12, timeout: TimeSpan.FromSeconds(15), what: "the return to the camp");
        back.F32(7).Should().BeInRange(160000, 180000);

        await player.CommandAsync("/level 10");
        await player.CommandAsync("/job 201");
        await player.WarpAsync(172132, 52042);
        (await player.TalkAsync(teleporter)).Offers(town).Should().BeTrue();
        player.Mark();
        player.Choose(town);
        (await player.ExpectAsync(12, what: "the town")).F32(7).Should().BeApproximately(6625, 200);
        await player.UntilAsync(() => player.Gold == 0, "the price");

        // The senior instructor's quest done, the east coast costs nothing.
        const string coast = "RunTeleport( 0 , 175711 ,56887 )";
        await using (var database = GameWorld.Telecaster())
        {
            database.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity { CharacterId = player.Id, Code = 1025, CompletedAt = DateTime.UtcNow });
            await database.SaveChangesAsync();
        }

        await player.WarpAsync(172132, 52042);
        (await player.TalkAsync(teleporter)).Offers(coast).Should().BeTrue();
        player.Mark();
        player.Choose(coast);
        (await player.ExpectAsync(12, what: "the coast")).F32(7).Should().BeApproximately(175711, 20);
    }

    [Test]
    public async Task A_paid_teleport_takes_its_price_and_refuses_the_poor()
    {
        const string trigger = "RunTeleport( 500 , 116799 , 58205 )";
        var players = await EnterAsync(new Setup { At = (6546, 6900), Gold = 600 }, new Setup { At = (6540, 6910), Gold = 499 });

        await OfferAsync(players[1], 1005, trigger);
        players[1].Choose(trigger);
        await players[1].ExpectNothingAsync(12);
        players[1].Gold.Should().Be(499);

        await OfferAsync(players[0], 1005, trigger);
        players[0].Choose(trigger);
        (await players[0].ExpectAsync(12)).F32(7).Should().BeApproximately(116799, 200);
        await players[0].UntilAsync(() => players[0].Gold == 100, "the price");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_town_answers_who_talks_to_it()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown });
        foreach (var npc in player.Npcs.OrderBy(player.DistanceTo).Take(8).ToArray())
        {
            player.Mark();
            player.Send(3002, npc.Handle);
            await player.ExpectAsync(3000, what: $"the page of {Player.ResourceOf(npc)}");
        }
    }

    private static async Task<Dialog> OfferAsync(Player player, int npc, string trigger)
    {
        var dialog = await player.TalkAsync(npc);
        dialog.Menu.Select(m => m.Trigger).Should().Contain(trigger);
        return dialog;
    }

    internal static async Task<Dictionary<int, long>> OpenShopAsync(Player player, int npc, string trigger)
    {
        await OfferAsync(player, npc, trigger);
        player.Choose(trigger);
        var market = await player.ExpectAsync(250, what: "the shop");
        return Enumerable.Range(0, market.U16(11)).ToDictionary(i => market.I32(13 + 16 * i), i => market.I64(17 + 16 * i));
    }
}
