using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Everything that moves items and gold between two players: nothing may be lost or made.</summary>
public sealed class TradeTests : TradeScenario
{
    [Test]
    public async Task Items_and_gold_change_hands_both_ways()
    {
        var (one, two) = await TradersAsync(new Setup { Gold = 1000, Items = new[] { (Token, 10L) } },
            new Setup { Gold = 50, Items = new[] { (101101, 1L) } });
        await OpenAsync(one, two);

        await OfferAsync(one, two, one.Item(Token), 4);
        await OfferGoldAsync(one, two, 300);
        await OfferAsync(two, one, two.Item(101101), 1);
        await ConfirmAsync(one, two);

        await one.ExpectAsync(280, f => f.U8(11) == Process, what: "the exchange");
        await two.ExpectAsync(280, f => f.U8(11) == Process, what: "the exchange");
        await one.UntilAsync(() => one.Gold == 700 && one.CountOf(Token) == 6 && one.CountOf(101101) >= 1, "its side of the exchange");
        await two.UntilAsync(() => two.Gold == 350 && two.CountOf(Token) == 4 && two.CountOf(101101) == 0, "its side of the exchange");

        await using var db = GameWorld.Telecaster();
        (await db.Characters.Where(c => c.CharacterName == one.Name).Select(c => c.Gold).SingleAsync()).Should().Be(700);
        (await db.Characters.Where(c => c.CharacterName == two.Name).Select(c => c.Gold).SingleAsync()).Should().Be(350);
    }

    [Test]
    public async Task A_trade_cannot_offer_more_than_the_pile_nor_more_gold_than_the_purse()
    {
        var (one, two) = await TradersAsync(new Setup { Gold = 100, Items = new[] { (Token, 10L) } }, new Setup());
        await OpenAsync(one, two);

        (await one.AskAsync(280, Fields(two, AddItem, one.Item(Token), 11))).Should().Be(ResultCode.NotExist);
        (await one.AskAsync(280, Fields(two, AddItem, one.Item(Token), -1))).Should().Be(ResultCode.NotExist);
        (await one.AskAsync(280, Fields(two, AddGold, null, 101))).Should().Be(ResultCode.NotExist);
        await two.ExpectNothingAsync(280, f => f.U8(11) is AddItem or AddGold);
    }

    [Test]
    public async Task Leaving_in_the_middle_of_a_trade_gives_everything_back()
    {
        var (one, two) = await TradersAsync(new Setup { Gold = 1000, Items = new[] { (Token, 10L) } }, new Setup());
        await OpenAsync(one, two);
        await OfferAsync(one, two, one.Item(Token), 10);
        await OfferGoldAsync(one, two, 1000);

        two.Mark();
        await one.ReconnectAsync();

        await two.ExpectAsync(280, f => f.U8(11) == Cancel, what: "the cancellation");
        one.Gold.Should().Be(1000);
        one.CountOf(Token).Should().Be(10);
    }

    [Test]
    public async Task A_player_too_far_or_unknown_cannot_be_asked()
    {
        var players = await EnterAsync(new Setup { At = (7300, 7600) }, new Setup { At = (7600, 7600) });

        (await players[0].AskAsync(280, Fields(players[1], Request))).Should().Be(ResultCode.TooFar);
        (await players[0].AskAsync(280, 99_999_999u, Request, new Pad(85))).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task An_offer_is_taken_back_and_only_what_remains_changes_hands()
    {
        var (one, two) = await TradersAsync(new Setup { Items = new[] { (Token, 10L), (602001, 5L) } }, new Setup());
        await OpenAsync(one, two);
        await OfferAsync(one, two, one.Item(Token), 4);
        await OfferAsync(one, two, one.Item(602001), 5);

        two.Mark();
        one.Send(280, Fields(two, RemoveItem, one.Item(Token), 4));
        (await two.ExpectAsync(280, f => f.U8(11) == RemoveItem, what: "the offer taken back")).I32(16).Should().Be(Token);
        (await one.AskAsync(280, Fields(two, RemoveItem, one.Item(Token), 4))).Should().Be(ResultCode.NotExist, "it is no longer offered");

        await ConfirmAsync(one, two);
        await two.UntilAsync(() => two.CountOf(602001) == 5, "the potions");
        await one.SettleAsync();
        (one.CountOf(Token), one.CountOf(602001), two.CountOf(Token)).Should().Be((10, 0, 0));
    }

    [Test]
    public async Task What_the_other_cannot_carry_stays_where_it_was()
    {
        const int potion = 602001;
        var (one, two) = await TradersAsync(new Setup { Items = new[] { (potion, 5000L) }, Gold = 500 }, new Setup());
        await OpenAsync(one, two);
        await OfferAsync(one, two, one.Item(potion), 5000);
        await RefusedAsync(one, two, ResultCode.TooHeavy);
        (one.CountOf(potion), two.CountOf(potion)).Should().Be((5000, 0));

        // Too rich: a purse holds ten billion.
        const long full = 10_000_000_000;
        (one, two) = await TradersAsync(new Setup { Gold = 500 }, new Setup { Gold = full });
        await OpenAsync(one, two);
        await OfferGoldAsync(one, two, 100);
        await RefusedAsync(one, two, ResultCode.TooMuchMoney);
        (one.Gold, two.Gold).Should().Be((500, full));
    }

    private static async Task RefusedAsync(Player one, Player two, ResultCode code)
    {
        Player.MarkAll(one, two);
        one.Send(280, Fields(two, Freeze));
        two.Send(280, Fields(one, Freeze));
        await two.ExpectAsync(280, f => f.U32(7) == one.Handle && f.U8(11) == Freeze, what: "the window of the other frozen");
        await one.ExpectAsync(280, f => f.U32(7) == two.Handle && f.U8(11) == Freeze, what: "the window of the other frozen");
        one.Send(280, Fields(two, Confirm));
        two.Send(280, Fields(one, Confirm));
        await one.ExpectResultAsync(280, code);
        await two.ExpectResultAsync(280, code);
        await one.SettleAsync();
    }

    [Test]
    public async Task A_booth_refuses_a_customer_who_cannot_carry_and_an_owner_who_cannot_be_paid()
    {
        const int potion = 602001;
        var (seller, buyer) = await StallholdersAsync(
            new Setup { Gold = 9_999_999_990, Items = new[] { (potion, 5000L), (Token, 5L) }, Character = c => c.Lv = 15 },
            new Setup { Gold = 10_000 });
        (await seller.AskAsync(700, Stall(1, (seller.Item(potion).Handle, 5000, 1L), (seller.Item(Token).Handle, 5, 100L)))).Should().Be(ResultCode.Success);
        await buyer.UntilAsync(() => buyer.Sees(seller), "the booth");
        var window = await LookAsync(buyer, seller);
        var potions = window.Single(record => BitConverter.ToInt32(record, 4) == potion);

        (await buyer.AskAsync(705, seller.Handle, (ushort)1, Asking(potions, 5000))).Should().Be(ResultCode.TooHeavy);
        var token = window.Single(record => BitConverter.ToInt32(record, 4) == Token);
        (await buyer.AskAsync(705, seller.Handle, (ushort)1, Asking(token, 1))).Should().Be(ResultCode.TooMuchMoney);

        // Nothing was kept back: the same units still sell.
        (buyer.Gold, seller.Gold).Should().Be((10_000, 9_999_999_990));
        (await buyer.AskAsync(705, seller.Handle, (ushort)1, Asking(potions, 5))).Should().Be(ResultCode.Success);
        await buyer.UntilAsync(() => buyer.CountOf(potion) == 5 && buyer.Gold == 9_995, "five potions");
    }

    [Test]
    public async Task A_booth_sells_part_of_a_pile_to_a_customer()
    {
        var (seller, buyer) = await StallholdersAsync(new Setup { Items = new[] { (Token, 10L) }, Character = c => c.Lv = 15 },
            new Setup { Gold = 1000 });
        var item = seller.Item(Token);
        buyer.Mark();
        seller.Send(700, new Text("Ma boutique", 49), (byte)1, (ushort)1, item.Handle, 8, 25L);
        await buyer.ExpectAsync(500, f => f.U32(7) == seller.Handle && (f.U32(11) & (1 << 10)) != 0, what: "the booth");

        buyer.Send(702, seller.Handle);
        var window = await buyer.ExpectAsync(703);
        (window.U16(12), window.I64(14 + 75)).Should().Be(((ushort)1, 25L));

        var record = window.AsSpan(14, 75).ToArray();
        BitConverter.GetBytes(3L).CopyTo(record, 16);
        (await buyer.AskAsync(705, seller.Handle, (ushort)1, record)).Should().Be(ResultCode.Success);

        await buyer.UntilAsync(() => buyer.Gold == 925 && buyer.CountOf(Token) == 3, "the purchase");
        await seller.UntilAsync(() => seller.Gold == 75 && seller.CountOf(Token) == 7, "the sale");
        (await seller.AskAsync(701)).Should().Be(ResultCode.Success);
    }

    [Test]
    public async Task A_booth_opens_at_the_flea_market_and_in_the_hidden_village_only()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.DevaTown, Items = new[] { (Token, 10L) } });
        (await player.AskAsync(711)).Should().Be(ResultCode.NotEnoughLevel);
        await player.CommandAsync("/level 15");

        var stall = Stall(1, (player.Item(Token).Handle, 5, 10L));
        (await player.AskAsync(711)).Should().Be(ResultCode.NotActableHere, "a town");
        (await player.AskAsync(700, stall)).Should().Be(ResultCode.NotActableHere);

        // The flea market, the Hidden Village and its auction hall.
        foreach (var (x, y) in new[] { (201500, 72700), (222000, 20500), (221618, 20120) })
        {
            await player.WarpAsync(x, y);
            (await player.AskAsync(711)).Should().Be(ResultCode.Success);
            (await player.AskAsync(700, stall)).Should().Be(ResultCode.Success);
            (await player.AskAsync(701)).Should().Be(ResultCode.Success);
        }
    }

    [Test]
    public async Task The_signs_of_the_booths_are_read_and_a_closed_booth_is_announced()
    {
        var (owner, passer) = await StallholdersAsync(new Setup { Items = new[] { (Token, 10L) }, Character = c => c.Lv = 15 }, new Setup());
        (await owner.AskAsync(700, Stall(1, (owner.Item(Token).Handle, 5, 10L)))).Should().Be(ResultCode.Success);

        passer.Mark();
        passer.Send(707, 2, owner.Handle, passer.Handle);
        var signs = await passer.ExpectAsync(708, what: "the names of the booths");
        (signs.I32(7), signs.U32(11), signs.Ascii(15, 49)).Should().Be((1, owner.Handle, "Ma boutique"));

        await LookAsync(passer, owner);
        (await passer.AskAsync(704, owner.Handle)).Should().Be(ResultCode.Success);
        (await passer.AskAsync(705, owner.Handle, (ushort)1, Asking(new byte[83], 1))).Should().NotBe(ResultCode.Success, "a booth no longer watched");

        await LookAsync(passer, owner);
        passer.Mark();
        (await owner.AskAsync(701)).Should().Be(ResultCode.Success);
        (await passer.ExpectAsync(709, what: "the closing")).U32(7).Should().Be(owner.Handle);
        (await passer.AskAsync(702, owner.Handle)).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task A_buying_booth_is_told_what_it_was_sold()
    {
        var (owner, seller) = await StallholdersAsync(new Setup { Gold = 100, Items = new[] { (Token, 1L) }, Character = c => c.Lv = 15 },
            new Setup { Items = new[] { (Token, 9L) } });
        (await owner.AskAsync(700, Stall(2, (owner.Item(Token).Handle, 5, 10L)))).Should().Be(ResultCode.Success);
        await seller.UntilAsync(() => seller.Sees(owner), "the booth");
        await LookAsync(seller, owner);
        owner.Mark();

        (await seller.AskAsync(706, owner.Handle, seller.Item(Token).Handle, 4)).Should().Be(ResultCode.Success);

        var news = await owner.ExpectAsync(710, what: "the news of the sale");
        news.U32(7).Should().Be(seller.Handle);
        await seller.UntilAsync(() => seller.Gold == 40 && seller.CountOf(Token) == 5, "the price of four tokens");
        await owner.UntilAsync(() => owner.Gold == 60 && owner.CountOf(Token) == 5, "the four tokens");
    }

    [Test]
    public async Task A_traded_creature_is_as_tired_as_it_was()
    {
        const int making = 45901, reagent = 800102, card = 540001;
        var (one, two) = await TradersAsync(
            new Setup { Admin = true, Character = c => c.Lv = 170, Items = new[] { (reagent, 2L) },
                Creatures = new[] { new Creature(2103, card, Level: 170, Enhance: 5, Skills: (making, 1)) } },
            new Setup { Admin = true, Character = c => c.Lv = 170 });
        var creature = await CreatureTests.SummonAsync(one, one.Item(card));
        one.Mark();
        one.CastBy(creature.Handle, making, creature.Handle);
        await one.ExpectAsync(403, f => f.U32(7) == creature.Handle && Remaining(f, making) > 0, TimeSpan.FromSeconds(20), "its cool time");
        one.Mark();
        one.Cast(4002, one.Item(card).Handle);
        await one.ExpectAsync(305, timeout: TimeSpan.FromSeconds(15), what: "the creature sent back");
        one.Send(303, (byte)0, 0u, 0u, 0u, 0u, 0u, 0u);
        await one.ExpectAsync(303, f => f.U32(8) == 0, what: "the empty formation");

        await OpenAsync(one, two);
        await OfferAsync(one, two, one.Item(card), 1);
        two.Mark();
        await ConfirmAsync(one, two);
        await two.UntilAsync(() => two.CountOf(card) == 1, "the card");
        var told = await two.ExpectAsync(403, f => Remaining(f, making) > 0, what: "what its creature waits for");
        Remaining(told, making).Should().BeGreaterThan(300_000, "an hour, less what has gone by");
    }

    /// <summary>The ticks a skill still cools for in a 403, 0 when it is ready or absent.</summary>
    private static uint Remaining(byte[] list, int skill)
    {
        for (var at = 14; at + 14 <= list.Length; at += 14)
            if (list.I32(at) == skill) return list.U32(at + 10);
        return 0;
    }
}
