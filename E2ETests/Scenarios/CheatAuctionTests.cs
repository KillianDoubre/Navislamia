namespace Navislamia.E2ETests.Scenarios;

/// <summary>Dishonest bidders and sellers: the house never pays twice nor gives twice.</summary>
public sealed class CheatAuctionTests : Scenario
{
    private const int Sword = 112101, Bound = 910002;

    [Test]
    public async Task Impossible_registrations_and_bids_are_refused()
    {
        var players = await EnterAsync(new Setup { Gold = 100_000, Items = new[] { (Sword, 1L), (Bound, 1L) } }, new Setup { Gold = 50_000 });
        var (seller, bidder) = (players[0], players[1]);
        var item = seller.Item(Sword).Handle;
        foreach (var (handle, count, start, instant, why) in new[]
                 {
                     (item, 2, 10_000L, 0L, "more than the pile"), (item, 0, 10_000L, 0L, "none"), (item, -1, 10_000L, 0L, "a negative count"),
                     (item, 1, -10_000L, 0L, "a negative price"), (item, 1, 10_000L, -1L, "a negative buyout"),
                     (item, 1, 10_000L, 9_999L, "a buyout under the price"), (item, 1, long.MaxValue, 0L, "an absurd price"),
                     (seller.Item(Bound).Handle, 1, 100_000L, 0L, "bound"), (bidder.Bag.Values.First().Handle, 1, 100_000L, 0L, "another's"),
                 })
            (await seller.AskAsync(1309, handle, count, start, instant, (byte)1)).Should().NotBe(ResultCode.Success, why);
        (seller.Gold, seller.CountOf(Sword)).Should().Be((100_000, 1));

        (await seller.AskAsync(1309, item, 1, 10_000L, 20_000L, (byte)1)).Should().Be(ResultCode.Success);
        var auction = await AuctionTests.FindAsync(bidder, seller.Name);
        foreach (var bid in new[] { 0L, -10_000L, long.MinValue, 9_999L, 50_001L, long.MaxValue })
            (await bidder.AskAsync(1306, auction, bid)).Should().NotBe(ResultCode.Success, $"a bid of {bid}");
        foreach (var unknown in new[] { 0, -1, int.MaxValue })
        {
            (await bidder.AskAsync(1306, unknown, 10_000L)).Should().NotBe(ResultCode.Success);
            (await bidder.AskAsync(1308, unknown)).Should().NotBe(ResultCode.Success);
        }

        (await seller.AskAsync(1306, auction, 10_000L)).Should().Be(ResultCode.AccessDenied, "it is its own");
        (await seller.AskAsync(1308, auction)).Should().Be(ResultCode.AccessDenied);
        bidder.Gold.Should().Be(50_000);
    }

    [Test]
    public async Task One_item_is_sold_once_whoever_asks_and_however_often()
    {
        var players = await EnterAsync(new Setup { Gold = 1_000, Items = new[] { (Sword, 1L) } }, new Setup { Gold = 50_000 }, new Setup { Gold = 50_000 });
        var (seller, first, second) = (players[0], players[1], players[2]);
        var register = Wire.Frame(1309, seller.Item(Sword).Handle, 1, 10_000L, 20_000L, (byte)1);
        await CheatEconomyTests.BurstAsync(seller, Enumerable.Repeat(register, 4));
        seller.Gold.Should().Be(700, "one tax");

        var auction = await AuctionTests.FindAsync(first, seller.Name);
        var buy = Wire.Frame(1308, auction);
        await Task.WhenAll(CheatEconomyTests.BurstAsync(first, Enumerable.Repeat(buy, 4)), CheatEconomyTests.BurstAsync(second, Enumerable.Repeat(buy, 4)),
            CheatEconomyTests.BurstAsync(seller, new[] { Wire.Frame(1310, auction), Wire.Frame(1310, auction) }));

        // Every keeping is asked for several times at once, until nothing is kept: an answer asked for less than a second
        // after the one before is refused, and asked for again.
        foreach (var player in players)
        {
            for (var round = 0; ; round++)
            {
                round.Should().BeLessThan(10, "the keeping of {0} must end up empty", player.Name);
                await Task.Delay(1_100);
                player.Mark();
                player.Send(1350, 1);
                await player.SettleAsync();
                if (player.Received(0).Any(result => result.U16(7) == 1350 && result.U16(9) == (ushort)ResultCode.NotExist)) break;
                if (player.Received(1351).FirstOrDefault() is not { } keeping) continue;
                await Task.Delay(1_100);
                await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(1352, keeping.I32(19)), 4));
            }
        }

        await CheatEconomyTests.LeaveAsync(players);
        var saved = await Task.WhenAll(players.Select(Saved.OfAsync));
        saved.Sum(s => s.InBag(Sword)).Should().Be(1);
        // Cancelled first: nobody paid. Bought first: 3 % of the price is the house's, and the tax comes back.
        saved.Sum(s => s.Gold).Should().BeOneOf(100_700, 101_000 - 600);
        (saved[0].InBag(Sword) == 1).Should().Be(saved[0].Gold == 700);
    }

    [Test]
    public async Task Nobody_takes_the_keeping_of_another()
    {
        var players = await EnterAsync(new Setup { Gold = 1_000, Items = new[] { (Sword, 1L) } }, new Setup { Gold = 1_000 });
        var (owner, thief) = (players[0], players[1]);
        (await owner.AskAsync(1309, owner.Item(Sword).Handle, 1, 10_000L, 0L, (byte)1)).Should().Be(ResultCode.Success);
        var auction = await AuctionTests.FindAsync(owner, owner.Name);
        (await thief.AskAsync(1310, auction)).Should().NotBe(ResultCode.Success);
        (await owner.AskAsync(1310, auction)).Should().Be(ResultCode.Success);
        await Task.Delay(1_100);
        owner.Send(1350, 1);
        var kept = (await owner.ExpectAsync(1351, what: "the keeping")).I32(19);

        (await thief.AskAsync(1352, kept)).Should().NotBe(ResultCode.Success);
        thief.CountOf(Sword).Should().Be(0);
        await AuctionTests.TakeEverythingAsync(owner);
        owner.CountOf(Sword).Should().Be(1);
    }
}
