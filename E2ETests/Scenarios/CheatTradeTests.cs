using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// Dishonest traders: what is offered and what is given must be the same thing, and what two players own together must be
/// the same before and after, whatever either client says.
/// </summary>
public sealed class CheatTradeTests : TradeScenario
{
    /// <summary>An event item that can neither be traded, sold, dropped, given away nor stored.</summary>
    private const int Bound = 910002;

    private const int Sword = 103101;

    [Test]
    public async Task Only_free_items_of_ones_own_bag_are_offered_and_each_once()
    {
        var (cheater, victim) = await TradersAsync(new Setup { Gold = 100, Items = new[] { (Token, 10L), (Bound, 1L), (Sword, 1L) } },
            new Setup { Items = new[] { (Token, 7L) } });
        (await cheater.EquipAsync(cheater.Item(Sword), 0)).Should().Be(ResultCode.Success);
        await cheater.UntilAsync(() => cheater.Item(Sword).Worn, "the sword in hand");
        await OpenAsync(cheater, victim);

        foreach (var (item, count, why) in new[]
                 {
                     (victim.Item(Token), 1L, "it is the other's"), (cheater.Item(Bound), 1L, "it is bound"),
                     (cheater.Item(Sword), 1L, "it is worn"), (cheater.Item(Token), 0L, "none"),
                     (cheater.Item(Token), long.MaxValue, "too many"), (cheater.Item(Token), long.MinValue, "negative"),
                 })
            (await cheater.AskAsync(280, Fields(victim, AddItem, item, count))).Should().NotBe(ResultCode.Success, why);
        foreach (var gold in new[] { -1L, 101L, long.MinValue, long.MaxValue })
            (await cheater.AskAsync(280, Fields(victim, AddGold, null, gold))).Should().NotBe(ResultCode.Success, $"{gold} gold");
        victim.Received(280).Where(f => f.U8(11) is AddItem or AddGold).Should().BeEmpty();

        await OfferAsync(cheater, victim, cheater.Item(Token), 6);
        (await cheater.AskAsync(280, Fields(victim, AddItem, cheater.Item(Token), 6))).Should().NotBe(ResultCode.Success, "twice the same pile");
        await ConfirmAsync(cheater, victim);
        await victim.UntilAsync(() => victim.CountOf(Token) == 13, "the six tokens");
        cheater.CountOf(Token).Should().Be(4);
    }

    [Test]
    public async Task What_was_frozen_does_not_change_and_an_unfrozen_window_is_not_confirmed()
    {
        var (cheater, victim) = await TradersAsync(new Setup { Gold = 500, Items = new[] { (Token, 10L) } }, new Setup { Gold = 1_000 });
        await OpenAsync(cheater, victim);
        await OfferAsync(cheater, victim, cheater.Item(Token), 10);
        await OfferGoldAsync(cheater, victim, 500);
        await OfferGoldAsync(victim, cheater, 1_000);
        Player.MarkAll(cheater, victim);
        cheater.Send(280, Fields(victim, Freeze));
        victim.Send(280, Fields(cheater, Freeze));
        await victim.ExpectAsync(280, f => f.U8(11) == Freeze && f.U32(7) == cheater.Handle);
        // Each freeze goes to both windows: the last of the four could pass for an answer to what follows.
        foreach (var frozen in new[] { cheater, victim })
            await cheater.ExpectAsync(280, f => f.U8(11) == Freeze && f.U32(7) == frozen.Handle);

        // The offer is taken back behind the frozen window, and the bag emptied by every other door.
        cheater.Mark();
        cheater.Send(280, Fields(victim, 4, cheater.Item(Token), 10));
        cheater.Send(280, Fields(victim, 11, cheater.Item(Token), 1));
        cheater.Send(280, Fields(victim, AddGold, null, 0));
        cheater.Send(203, cheater.Item(Token).Handle, 10);
        cheater.Send(208, (byte)1, cheater.Item(Token).Handle, 10L);
        cheater.Send(252, cheater.Item(Token).Handle, (ushort)10);
        await cheater.SettleAsync();
        cheater.Received(280).Should().BeEmpty();

        cheater.Send(280, Fields(victim, Confirm));
        victim.Send(280, Fields(cheater, Confirm));
        await victim.UntilAsync(() => victim.Gold == 500 && victim.CountOf(Token) == 10, "all that was shown");
        await cheater.UntilAsync(() => cheater.Gold == 1_000 && cheater.CountOf(Token) == 0, "the other side");

        var (third, fourth) = await TradersAsync(new Setup { Items = new[] { (Token, 10L) } }, new Setup { Gold = 1_000 });
        await OpenAsync(third, fourth);
        await OfferGoldAsync(fourth, third, 1_000);
        third.Send(280, Fields(fourth, Freeze));
        third.Send(280, Fields(fourth, Confirm));
        await fourth.ExpectAsync(280, f => f.U8(11) == Cancel, what: "the end of a trade confirmed too early");
        fourth.Gold.Should().Be(1_000);
    }

    [Test]
    public async Task The_same_gold_is_not_promised_to_a_trade_and_spent_elsewhere()
    {
        var (cheater, victim) = await TradersAsync(new Setup { Gold = 1_000, Items = new[] { (Token, 10L) } }, new Setup { Items = new[] { (Sword, 1L) } });
        await OpenAsync(cheater, victim);
        await OfferGoldAsync(cheater, victim, 1_000);
        await OfferAsync(cheater, victim, cheater.Item(Token), 10);
        await OfferAsync(victim, cheater, victim.Item(Sword), 1);
        Player.MarkAll(cheater, victim);
        cheater.Send(280, Fields(victim, Freeze));
        await victim.ExpectAsync(280, f => f.U8(11) == Freeze && f.U32(7) == cheater.Handle, what: "the lock of the other");
        victim.Send(280, Fields(cheater, Freeze));
        victim.Send(280, Fields(cheater, Confirm));
        await cheater.ExpectAsync(280, f => f.U8(11) == Confirm && f.U32(7) == victim.Handle);

        // The confirmation and everything that could spend the same things, in one write; then the line is cut.
        await CheatEconomyTests.BurstAsync(cheater, new[]
        {
            Wire.Frame(280, Fields(victim, Confirm)), Wire.Frame(280, Fields(victim, Confirm)), Wire.Frame(280, Fields(victim, Cancel)),
            Wire.Frame(203, cheater.Item(Token).Handle, 10), Wire.Frame(258, 1_000L, (byte)0, (byte)0), Wire.Frame(27)
        });
        await CheatEconomyTests.LeaveAsync(cheater, victim);

        var (a, b) = (await Saved.OfAsync(cheater), await Saved.OfAsync(victim));
        (a.Gold + b.Gold, a.InBag(Token) + b.InBag(Token), a.InBag(Sword) + b.InBag(Sword)).Should().Be((1_000, 10, 1 + 0));
        (b.Gold == 1_000).Should().Be(b.InBag(Token) == 10, "all of it changed hands, or none").And.Be(a.InBag(Sword) == 1);
    }

    [Test]
    public async Task Nobody_is_drawn_into_a_trade_and_a_third_player_changes_nothing()
    {
        var (one, two) = await TradersAsync(new Setup { Gold = 100, Items = new[] { (Token, 10L) } }, new Setup());
        var third = await EnterAsync(new Setup { At = ((int)one.X + 10, 7100), Gold = 5 });
        await third.UntilAsync(() => third.Sees(one) && third.Sees(two), "the traders");

        (await third.AskAsync(280, Fields(one, Accept))).Should().Be(ResultCode.AccessDenied, "nobody asked");
        await OpenAsync(one, two);
        (await third.AskAsync(280, Fields(one, Request))).Should().Be(ResultCode.AccessDenied, "it trades already");
        (await third.AskAsync(280, Fields(two, Accept))).Should().Be(ResultCode.AccessDenied);
        third.Send(280, Fields(one, AddGold, null, 5));
        third.Send(280, Fields(one, Freeze));
        third.Send(280, Fields(one, Cancel));
        await third.SettleAsync();

        await OfferAsync(one, two, one.Item(Token), 10);
        await ConfirmAsync(one, two);
        await two.UntilAsync(() => two.CountOf(Token) == 10, "the trade goes through");
    }

    [Test]
    public async Task A_trade_ends_when_the_two_part()
    {
        var (one, two) = await TradersAsync(new Setup { Admin = true, Items = new[] { (Token, 10L) } }, new Setup());
        await OpenAsync(one, two);
        await OfferAsync(one, two, one.Item(Token), 10);
        two.Mark();
        await one.WarpAsync(6700, 8800);

        (await one.AskAsync(280, Fields(two, Freeze))).Should().Be(ResultCode.TooFar);
        await two.ExpectAsync(280, f => f.U8(11) == Cancel, what: "the end of the trade");
    }

    [Test]
    public async Task A_booth_declares_only_what_it_may_sell()
    {
        var owner = await EnterAsync(new Setup { At = (201000, 73045), Items = new[] { (Token, 10L), (Bound, 1L), (Sword, 1L) }, Character = c => c.Lv = 15 });
        var other = await EnterAsync(new Setup { At = (201020, 73045), Items = new[] { (Token, 10L) } });
        (await owner.EquipAsync(owner.Item(Sword), 0)).Should().Be(ResultCode.Success);
        await owner.UntilAsync(() => owner.Item(Sword).Worn, "the sword in hand");
        var token = owner.Item(Token).Handle;

        foreach (var (lines, why) in new ((uint, int, long)[], string)[]
                 {
                     (new[] { (token, 11, 5L) }, "more than the pile"), (new[] { (token, 0, 5L) }, "nothing"),
                     (new[] { (token, -5, 5L) }, "a negative count"), (new[] { (token, 5, 0L) }, "for free"),
                     (new[] { (token, 5, -100L) }, "a negative price"), (new[] { (token, 5, long.MaxValue) }, "an absurd price"),
                     (new[] { (token, 6, 5L), (token, 6, 5L) }, "the same pile twice"),
                     (new[] { (other.Item(Token).Handle, 1, 5L) }, "somebody else's"),
                     (new[] { (owner.Item(Bound).Handle, 1, 5L) }, "bound"), (new[] { (owner.Item(Sword).Handle, 1, 5L) }, "worn"),
                 })
            (await owner.AskAsync(700, Stall(1, lines))).Should().NotBe(ResultCode.Success, why);
        (owner.Status & (1 << 10)).Should().Be(0);

        (await owner.AskAsync(700, Stall(1, (token, 10, 5L)))).Should().Be(ResultCode.Success);
        foreach (var frame in new[]
                 {
                     Wire.Frame(203, token, 5), Wire.Frame(208, (byte)1, token, 5L), Wire.Frame(252, token, (ushort)5), Wire.Frame(212, token, (byte)0, 5L)
                 })
            owner.Send(frame);
        await owner.SettleAsync();
        owner.CountOf(Token).Should().Be(10, "the pile stays behind the stall");
    }

    [Test]
    public async Task A_customer_pays_the_declared_price_for_the_declared_goods()
    {
        var (owner, buyer) = await StallholdersAsync(new Setup { Items = new[] { (Token, 10L), (Sword, 1L) }, Character = c => c.Lv = 15 },
            new Setup { Gold = 1_000 });
        (await owner.AskAsync(700, Stall(1, (owner.Item(Token).Handle, 4, 100L)))).Should().Be(ResultCode.Success);
        await buyer.UntilAsync(() => buyer.Sees(owner), "the booth");

        (await buyer.AskAsync(705, owner.Handle, (ushort)1, new Pad(75))).Should().NotBe(ResultCode.Success, "the window was never opened");
        var record = (await LookAsync(buyer, owner)).Single();
        foreach (var count in new[] { 0L, -3L, 5L, long.MinValue, long.MaxValue })
            (await buyer.AskAsync(705, owner.Handle, (ushort)1, Asking(record, count))).Should().NotBe(ResultCode.Success, $"{count} units");
        var hidden = Asking(record, 1);
        BitConverter.GetBytes(owner.Item(Sword).Handle).CopyTo(hidden, 0);
        BitConverter.GetBytes(Sword).CopyTo(hidden, 4);
        (await buyer.AskAsync(705, owner.Handle, (ushort)1, hidden)).Should().NotBe(ResultCode.Success, "the sword is not on sale");
        (await buyer.AskAsync(705, owner.Handle, (ushort)2, Asking(record, 1), Asking(record, 1))).Should().NotBe(ResultCode.Success, "the same line twice");
        (await owner.AskAsync(705, owner.Handle, (ushort)1, Asking(record, 1))).Should().NotBe(ResultCode.Success, "one's own booth");

        await CheatEconomyTests.BurstAsync(buyer, Enumerable.Repeat(Wire.Frame(705, owner.Handle, (ushort)1, Asking(record, 3)), 5));
        await CheatEconomyTests.LeaveAsync(owner, buyer);
        var (a, b) = (await Saved.OfAsync(owner), await Saved.OfAsync(buyer));
        (a.Gold, a.InBag(Token), b.Gold, b.InBag(Token)).Should().Be((300, 7, 700, 3));
        a.InBag(Sword).Should().Be(1);
    }

    [Test]
    public async Task A_booth_closes_with_the_death_of_its_owner()
    {
        var (owner, buyer) = await StallholdersAsync(new Setup { Admin = true, Items = new[] { (Token, 10L) }, Character = c => c.Lv = 15 },
            new Setup { Gold = 1_000 });
        (await owner.AskAsync(700, Stall(1, (owner.Item(Token).Handle, 10, 5L)))).Should().Be(ResultCode.Success);
        await buyer.UntilAsync(() => buyer.Sees(owner), "the booth");
        var record = (await LookAsync(buyer, owner)).Single();

        Player.MarkAll(owner, buyer);
        owner.Say("/die");
        await buyer.ExpectAsync(709, f => f.U32(7) == owner.Handle, what: "the window closed");
        await owner.UntilAsync(() => (owner.Status & (1 << 10)) == 0, "no stall any more");
        (await buyer.AskAsync(705, owner.Handle, (ushort)1, Asking(record, 5))).Should().NotBe(ResultCode.Success);
        (owner.CountOf(Token), buyer.Gold).Should().Be((10L, 1_000L));
    }

    [Test]
    public async Task A_buying_booth_pays_for_the_sword_it_shows_not_for_a_lesser_one()
    {
        var (owner, seller) = await StallholdersAsync(new Setup { Gold = 1_000, Items = new[] { (Sword, 1L), (Token, 1L) }, Character = c => c.Lv = 15 },
            new Setup { Items = new[] { (Sword, 2L), (Token, 9L) } });
        await using (var db = GameWorld.Telecaster())
        {
            await owner.DisconnectAsync();
            var handle = (long)owner.Item(Sword).Handle;
            await db.Items.Where(i => i.Id == handle).ExecuteUpdateAsync(set => set.SetProperty(i => i.Enhance, 10u));
        }

        await owner.ReconnectAsync();
        (await owner.AskAsync(700, Stall(2, (owner.Item(Sword).Handle, 1, 900L), (owner.Item(Token).Handle, 5, 10L)))).Should().Be(ResultCode.Success);
        await seller.UntilAsync(() => seller.Sees(owner), "the booth");
        await LookAsync(seller, owner);

        (await seller.AskAsync(706, owner.Handle, seller.Item(Sword).Handle, 1)).Should().NotBe(ResultCode.Success, "a +0 is not the +10 of the stall");
        foreach (var count in new[] { 0, -1, 6, int.MaxValue })
            (await seller.AskAsync(706, owner.Handle, seller.Item(Token).Handle, count)).Should().NotBe(ResultCode.Success, $"{count} tokens");
        (await seller.AskAsync(706, owner.Handle, owner.Item(Token).Handle, 1)).Should().NotBe(ResultCode.Success, "it is the owner's own");
        (await seller.AskAsync(706, owner.Handle, seller.Item(Token).Handle, 5)).Should().Be(ResultCode.Success);

        await seller.UntilAsync(() => seller.Gold == 50 && seller.CountOf(Token) == 4, "the price of five");
        await owner.UntilAsync(() => owner.Gold == 950 && owner.CountOf(Token) == 6, "the five tokens");
    }

    [Test]
    public async Task A_booth_that_promises_gold_it_no_longer_has_buys_nothing()
    {
        var (owner, seller) = await StallholdersAsync(new Setup { Gold = 30, Items = new[] { (Token, 1L) }, Character = c => c.Lv = 15 },
            new Setup { Items = new[] { (Token, 9L) } });
        (await owner.AskAsync(700, Stall(2, (owner.Item(Token).Handle, 9, 10L)))).Should().Be(ResultCode.Success);
        await seller.UntilAsync(() => seller.Sees(owner), "the booth");
        await LookAsync(seller, owner);

        (await seller.AskAsync(706, owner.Handle, seller.Item(Token).Handle, 4)).Should().Be(ResultCode.NotEnoughMoney);
        (await seller.AskAsync(706, owner.Handle, seller.Item(Token).Handle, 3)).Should().Be(ResultCode.Success);
        await owner.UntilAsync(() => owner.Gold == 0 && owner.CountOf(Token) == 4, "three tokens for thirty");
    }
}
