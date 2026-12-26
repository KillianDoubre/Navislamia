namespace Navislamia.E2ETests.Scenarios;

/// <summary>The auction house and its keeping: gold and items must come out exactly even.</summary>
public sealed class AuctionTests : Scenario
{
    /// <summary>After a search every auction request answers CoolTime for 3 s.</summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3.1);

    [Test]
    public async Task A_bid_is_beaten_and_a_buyout_pays_everybody()
    {
        var players = await EnterAsync(new Setup { Gold = 1_000, Items = new[] { (112101, 1L) } }, new Setup { Gold = 50_000 }, new Setup { Gold = 50_000 });
        var (seller, first, second) = (players[0], players[1], players[2]);
        var item = seller.Item(112101);

        (await seller.AskAsync(1309, item.Handle, 1, 10_000L, 20_000L, (byte)1)).Should().Be(ResultCode.Success);
        await seller.UntilAsync(() => seller.CountOf(112101) == 0 && seller.Gold == 700, "the item gone and 3 % of tax");

        var auction = await FindAsync(first, seller.Name);
        (await first.AskAsync(1306, auction, 10_000L)).Should().Be(ResultCode.Success);
        await first.UntilAsync(() => first.Gold == 40_000, "the bid taken");
        (await second.AskAsync(1306, auction, 10_050L)).Should().NotBe(ResultCode.Success, "less than 1 % more");

        (await second.AskAsync(1308, auction)).Should().Be(ResultCode.Success);
        await second.UntilAsync(() => second.Gold == 30_000, "the price of the buyout");

        await TakeEverythingAsync(first);
        first.Gold.Should().Be(50_000, "the beaten bid comes back");
        await TakeEverythingAsync(second);
        second.CountOf(112101).Should().Be(1);
        await TakeEverythingAsync(seller);
        seller.Gold.Should().Be(700 + 19_400 + 300, "the price less 3 %, and the tax back");
    }

    [Test]
    public async Task Part_of_a_pile_is_sold_and_a_full_purse_leaves_its_gold_in_the_keeping()
    {
        const int potion = 602001;
        const long full = 10_000_000_000;
        var players = await EnterAsync(new Setup { Admin = true, Gold = 10_000, Items = new[] { (potion, 10L) } }, new Setup { Gold = 50_000 });
        var (seller, buyer) = (players[0], players[1]);

        (await seller.AskAsync(1309, seller.Item(potion).Handle, 4, 5_000L, 20_000L, (byte)1)).Should().Be(ResultCode.Success);
        await seller.UntilAsync(() => seller.CountOf(potion) == 6, "the four potions gone");
        (await seller.AskAsync(1309, seller.Item(potion).Handle, 7, 5_000L, 20_000L, (byte)1)).Should().NotBe(ResultCode.Success, "six are left");

        var auction = await FindAsync(buyer, seller.Name);
        (await buyer.AskAsync(1308, auction)).Should().Be(ResultCode.Success);
        await TakeEverythingAsync(buyer);
        buyer.CountOf(potion).Should().Be(4);
        seller.CountOf(potion).Should().Be(6);

        await seller.CommandAsync($"/gold {full - seller.Gold}");
        await seller.UntilAsync(() => seller.Gold == full, "a full purse");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Task.Delay(1100);
            seller.Send(1350, 1);
            var keeping = await seller.ExpectAsync(1351, what: "the keeping");
            keeping.I32(15).Should().Be(2, "the price and the tax wait");
            await Task.Delay(1100);
            (await seller.AskAsync(1352, keeping.I32(19))).Should().Be(ResultCode.TooMuchMoney);
        }

        seller.Gold.Should().Be(full);
    }

    [Test]
    public async Task An_auction_is_cancelled_by_its_seller_only()
    {
        var players = await EnterAsync(new Setup { Gold = 1_000, Items = new[] { (112101, 1L) } }, new Setup { Gold = 50_000 });
        var (seller, other) = (players[0], players[1]);
        (await seller.AskAsync(1309, seller.Item(112101).Handle, 1, 10_000L, 0L, (byte)1)).Should().Be(ResultCode.Success);
        var auction = await FindAsync(other, seller.Name);

        (await other.AskAsync(1310, auction)).Should().Be(ResultCode.AccessDenied);
        (await other.AskAsync(1308, auction)).Should().Be(ResultCode.NotActable, "no buyout price");
        (await seller.AskAsync(1310, auction)).Should().Be(ResultCode.Success);

        await TakeEverythingAsync(seller);
        seller.CountOf(112101).Should().Be(1);
        seller.Gold.Should().Be(700, "the tax is not given back");
    }

    [Test]
    public async Task Too_cheap_worn_or_unpaid_registrations_are_refused()
    {
        var player = await EnterAsync(new Setup { Gold = 5, Items = new[] { (112101, 1L) } });
        var item = player.Item(112101);

        (await player.AskAsync(1309, item.Handle, 1, 1L, 0L, (byte)1)).Should().Be(ResultCode.TooCheap);
        (await player.AskAsync(1309, item.Handle, 1, 10_000L, 0L, (byte)1)).Should().Be(ResultCode.NotEnoughMoney);
        var worn = player.Bag.Values.First(i => i.Wear == 0);
        (await player.AskAsync(1309, worn.Handle, 1, 100L, 0L, (byte)1)).Should().NotBe(ResultCode.Success);
        player.CountOf(112101).Should().Be(1);
    }

    /// <summary>The two windows that follow one's own business: what I sell, what I bid on.</summary>
    [Test]
    public async Task The_seller_and_the_bidders_follow_their_auctions()
    {
        var players = await EnterAsync(new Setup { Gold = 1_000, Items = new[] { (112101, 1L) } }, new Setup { Gold = 50_000 }, new Setup { Gold = 50_000 });
        var (seller, first, second) = (players[0], players[1], players[2]);
        (await seller.AskAsync(1309, seller.Item(112101).Handle, 1, 10_000L, 20_000L, (byte)1)).Should().Be(ResultCode.Success);
        var auction = await FindAsync(first, seller.Name);

        (await FollowAsync(seller, 1302)).Should().Equal((auction, (byte)1));
        (await first.AskAsync(1304, 1)).Should().Be(ResultCode.NotExist, "no bid yet");
        await Task.Delay(Cooldown);

        (await first.AskAsync(1306, auction, 10_000L)).Should().Be(ResultCode.Success);
        (await FollowAsync(seller, 1302)).Should().Equal((auction, (byte)2));
        (await FollowAsync(first, 1304)).Should().Equal((auction, (byte)1));

        await Task.Delay(Cooldown);
        (await second.AskAsync(1306, auction, 11_000L)).Should().Be(ResultCode.Success);
        (await FollowAsync(first, 1304)).Should().Equal((auction, (byte)2));
        (await FollowAsync(second, 1304)).Should().Equal((auction, (byte)1));
        await Task.Delay(Cooldown);
        (await second.AskAsync(1302, 1)).Should().Be(ResultCode.NotExist, "another player's sale");
    }

    /// <summary>(auction, status) of the first page of <c>1302</c> or <c>1304</c>.</summary>
    private static async Task<(int Auction, byte Status)[]> FollowAsync(Player player, ushort list)
    {
        await Task.Delay(Cooldown);
        player.Mark();
        player.Send(list, 1);
        var page = await player.ExpectAsync((ushort)(list + 1), what: $"the answer to {list}");
        return Enumerable.Range(0, page.I32(15)).Select(i => (page.I32(19 + 97 * i), page.U8(19 + 97 * i + 96))).ToArray();
    }

    /// <summary>The auction of this seller, from the search window.</summary>
    internal static async Task<int> FindAsync(Player player, string seller)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            player.Send(1300, -1, -1, new Text("", 31), 1, false);
            var page = await player.ExpectAsync(1301, what: "the search result");
            for (var i = 0; i < page.I32(15); i++)
            {
                var at = 19 + 128 * i;
                if (page.Ascii(at + 96, 31) != seller) continue;
                await Task.Delay(Cooldown);
                return page.I32(at);
            }

            await Task.Delay(Cooldown);
        }

        throw new AssertionException($"no auction of {seller}. {player.Describe()}");
    }

    internal static async Task TakeEverythingAsync(Player player)
    {
        await Task.Delay(1100);
        player.Send(1350, 1);
        var keeping = await player.ExpectAsync(1351, what: "the keeping");
        var ids = Enumerable.Range(0, keeping.I32(15)).Select(i => keeping.I32(19 + 96 * i)).ToArray();
        ids.Should().NotBeEmpty();
        foreach (var id in ids)
        {
            await Task.Delay(1100);
            (await player.AskAsync(1352, id)).Should().Be(ResultCode.Success);
        }

        await player.SettleAsync();
    }
}
