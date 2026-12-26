using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// A modified client against the purse and the bag: impossible counts, somebody else's things, and above all the same
/// request many times in one write, where a check and its effect could be parted. The database has the last word.
/// </summary>
public sealed class CheatEconomyTests : Scenario
{
    private const int Coin = 601001, Potion = 602001, Sword = 112101, Bag = 609019, InBag = 609017;
    private static readonly (int X, int Y) Merchant = (8306, 6850);
    private const string Goods = "open_market( 'flat_sum_deva_etc' )";

    private static async Task AwayAsync(Player player)
    {
        var (x, y) = Places.Ground();
        await player.WarpAsync(x, y);
    }

    [Test]
    public async Task The_same_pile_is_not_sold_twice()
    {
        var player = await EnterAsync(new Setup { At = Merchant, Items = new[] { (Potion, 11L) } });
        await NpcTests.OpenShopAsync(player, 1007, Goods);
        var pile = player.Item(Potion);
        (await player.AskAsync(252, pile.Handle, (ushort)1)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Gold > 0, "the price of one");
        var price = player.Gold;

        await BurstAsync(player, Enumerable.Repeat(Wire.Frame(252, pile.Handle, (ushort)6), 8));

        player.Received(Frames.Result).Count(f => f.U16(7) == 252 && f.U16(9) == 0).Should().Be(1);
        await LeaveAsync(player);
        var saved = await Saved.OfAsync(player);
        (saved.Gold, saved.InBag(Potion)).Should().Be((7 * price, 4));
    }

    [Test]
    public async Task Nothing_worn_missing_or_beyond_the_pile_is_sold()
    {
        var players = await EnterAsync(new Setup { At = Merchant, Items = new[] { (Potion, 3L) } }, new Setup { At = Merchant, Items = new[] { (Potion, 5L) } });
        var (cheater, victim) = (players[0], players[1]);
        await NpcTests.OpenShopAsync(cheater, 1007, Goods);

        (await cheater.AskAsync(252, victim.Item(Potion).Handle, (ushort)1)).Should().NotBe(ResultCode.Success, "it is somebody else's");
        (await cheater.AskAsync(252, cheater.Bag.Values.First(i => i.Wear == 0).Handle, (ushort)1)).Should().NotBe(ResultCode.Success, "it is worn");
        (await cheater.AskAsync(252, cheater.Item(Potion).Handle, (ushort)4)).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(252, cheater.Item(Potion).Handle, (ushort)0)).Should().NotBe(ResultCode.Success);

        await LeaveAsync(cheater, victim);
        (await Saved.OfAsync(cheater)).Gold.Should().Be(0);
        (await Saved.OfAsync(victim)).InBag(Potion).Should().Be(5);
    }

    [Test]
    public async Task Nothing_is_sold_or_bought_away_from_the_counter()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Merchant, Gold = 1_000, Items = new[] { (Potion, 5L) } });
        (await player.AskAsync(252, player.Item(Potion).Handle, (ushort)1)).Should().Be(ResultCode.NotActable, "no shop was opened");
        await NpcTests.OpenShopAsync(player, 1007, Goods);

        await AwayAsync(player);

        (await player.AskAsync(252, player.Item(Potion).Handle, (ushort)1)).Should().Be(ResultCode.NotActable);
        (await player.AskAsync(251, Potion, (ushort)1)).Should().NotBe(ResultCode.Success);
        (player.Gold, player.CountOf(Potion)).Should().Be((1_000, 5));
    }

    [Test]
    public async Task The_storage_does_not_follow_the_player()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.DevaTown, Gold = 1_000, Items = new[] { (Potion, 5L) } });
        await ItemTests.OpenStorageAsync(player);

        await AwayAsync(player);

        (await player.AskAsync(212, player.Item(Potion).Handle, (byte)0, 5L)).Should().Be(ResultCode.NotActable);
        (await player.AskAsync(212, 0u, (byte)2, 500L)).Should().Be(ResultCode.NotActable);
        (player.Gold, player.CountOf(Potion)).Should().Be((1_000, 5));
    }

    [Test]
    public async Task The_dead_neither_trade_nor_touch_their_items()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Merchant, Gold = 1_000, Items = new[] { (Potion, 5L), (Sword, 1L) } });
        await NpcTests.OpenShopAsync(player, 1007, Goods);
        player.Send(203, player.Item(Potion).Handle, 1);
        var ground = await player.ExpectAsync(205, f => f.U8(11) == 1, what: "a potion on the ground");
        ground.U32(7).Should().Be(player.Item(Potion).Handle);
        var lying = player.World.Values.Last(o => o.Enter.U8(7) == 2 && o.Enter.U8(25) == 2).Handle;
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");

        foreach (var (id, fields) in new (int, object[])[]
                 {
                     (252, new object[] { player.Item(Potion).Handle, (ushort)1 }), (251, new object[] { Potion, (ushort)1 }),
                     (203, new object[] { player.Item(Potion).Handle, 1 }), (208, new object[] { (byte)1, player.Item(Potion).Handle, 1L }),
                     (204, new object[] { player.Handle, lying }), (200, new object[] { (sbyte)0, player.Item(Sword).Handle, 0u }),
                     (253, new object[] { player.Item(Potion).Handle, player.Handle, new Pad(32) }),
                 })
            (await player.AskAsync((ushort)id, fields)).Should().Be(ResultCode.NotActable, $"{id} is not for the dead");

        (player.Gold, player.CountOf(Potion)).Should().Be((1_000, 4));
    }

    [Test]
    public async Task A_burst_of_purchases_never_passes_the_purse()
    {
        var player = await EnterAsync(new Setup { At = Merchant, Gold = 1_000 });
        var price = (await NpcTests.OpenShopAsync(player, 1007, Goods))[Potion];
        var affordable = 1_000 / price;

        await BurstAsync(player, Enumerable.Repeat(Wire.Frame(251, Potion, (ushort)1), 30)
            .Append(Wire.Frame(251, Potion, ushort.MaxValue)));

        await LeaveAsync(player);
        var saved = await Saved.OfAsync(player);
        saved.InBag(Potion).Should().Be(Math.Min(30, affordable));
        saved.Gold.Should().Be(1_000 - saved.InBag(Potion) * price);
    }

    [Test]
    public async Task An_item_goes_to_one_place_only_whatever_is_asked_at_once()
    {
        const int copies = 8;
        var player = await EnterAsync(new Setup { At = Merchant, Gold = 100_000, Items = Enumerable.Repeat((Sword, 1L), copies).ToArray() });
        await NpcTests.OpenShopAsync(player, 1007, Goods);
        var swords = player.ItemsOf(Sword).ToArray();
        swords.Should().HaveCount(copies);

        await BurstAsync(player, swords.SelectMany((sword, i) =>
        {
            var ways = new[]
            {
                Wire.Frame(252, sword.Handle, (ushort)1), Wire.Frame(203, sword.Handle, 1), Wire.Frame(208, (byte)1, sword.Handle, 1L),
                Wire.Frame(1309, sword.Handle, 1, 10_000L, 20_000L, (byte)1),
            };
            return ways.Skip(i % ways.Length).Concat(ways.Take(i % ways.Length));
        }));

        var sold = player.Received(Frames.Result).Count(f => f.U16(7) == 252 && f.U16(9) == 0);
        var dropped = player.Received(205).Count(f => f.U8(11) == 1);
        var destroyed = player.Received(209).Length;
        var listed = player.Received(Frames.Result).Count(f => f.U16(7) == 1309 && f.U16(9) == 0);
        await LeaveAsync(player);
        var held = (await Saved.OfAsync(player)).InBag(Sword);
        // The drop also announces its removal with a 209.
        (sold + destroyed + listed + held).Should().Be(copies, $"sold {sold}, dropped {dropped}, destroyed {destroyed - dropped}, listed {listed}, held {held}");
        await using var db = GameWorld.Telecaster();
        (await db.AuctionListings.CountAsync(a => a.SellerName == player.Name)).Should().Be(listed);
    }

    [Test]
    public async Task A_pile_is_not_dropped_beyond_what_it_holds()
    {
        var player = await EnterAsync(new Setup { At = (172000, 53600), Items = new[] { (Coin, 10L) } });
        var pile = player.Item(Coin);
        // Zero units go to jail: BotJailTests.
        foreach (var count in new[] { -1, int.MinValue })
        {
            player.Send(203, pile.Handle, count);
            (await player.ExpectAsync(205)).U8(11).Should().Be(0, $"{count} units");
        }

        await BurstAsync(player, Enumerable.Repeat(Wire.Frame(203, pile.Handle, 6), 5).Append(Wire.Frame(203, pile.Handle, int.MaxValue)));

        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.ItemKind), "the pile on the ground");
        await player.SettleAsync();
        player.World.Values.Where(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Coin).Sum(o => o.Enter.I64(34))
            .Should().Be(10 - player.CountOf(Coin));
        await LeaveAsync(player);
        (await Saved.OfAsync(player)).InBag(Coin).Should().Be(player.CountOf(Coin));
    }

    [Test]
    public async Task Destroying_impossible_counts_or_somebody_elses_item_changes_nothing()
    {
        var players = await EnterAsync(new Setup { Items = new[] { (Coin, 10L) } }, new Setup { Items = new[] { (Coin, 10L) } });
        var (cheater, victim) = (players[0], players[1]);

        await BurstAsync(cheater, new[]
        {
            Wire.Frame(208, (byte)1, cheater.Item(Coin).Handle, -5L), Wire.Frame(208, (byte)1, cheater.Item(Coin).Handle, 0L),
            Wire.Frame(208, (byte)1, cheater.Item(Coin).Handle, long.MinValue), Wire.Frame(208, (byte)1, victim.Item(Coin).Handle, 10L),
            Wire.Frame(208, (byte)1, cheater.Bag.Values.First(i => i.Wear == 0).Handle, 1L),
        });

        await LeaveAsync(cheater, victim);
        (await Saved.OfAsync(cheater)).InBag(Coin).Should().Be(10);
        (await Saved.OfAsync(victim)).InBag(Coin).Should().Be(10);
    }

    [Test]
    public async Task The_storage_neither_makes_nor_loses_anything()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown, Gold = 1_000, Items = new[] { (Coin, 10L) } });
        await ItemTests.OpenStorageAsync(player);
        var pile = player.Item(Coin).Handle;

        await BurstAsync(player, new[] { -1L, 0L, long.MinValue, long.MaxValue }.SelectMany(count => new[]
        {
            Wire.Frame(212, pile, (byte)0, count == long.MaxValue ? 11L : count), Wire.Frame(212, 0u, (byte)2, count), Wire.Frame(212, 0u, (byte)3, count),
        }).Concat(Enumerable.Repeat(Wire.Frame(212, 0u, (byte)2, 600L), 6)).Concat(Enumerable.Repeat(Wire.Frame(212, pile, (byte)0, 6L), 6)));
        await BurstAsync(player, player.ItemsOf(Coin).Where(i => i.InStorage).SelectMany(i => Enumerable.Repeat(Wire.Frame(212, i.Handle, (byte)1, 4L), 6))
            .Concat(Enumerable.Repeat(Wire.Frame(212, 0u, (byte)3, 400L), 6)));

        await LeaveAsync(player);
        var saved = await Saved.OfAsync(player);
        (saved.Gold + saved.StoredGold, saved.InBag(Coin) + saved.InStorage(Coin)).Should().Be((1_000, 10));
        saved.Gold.Should().BeInRange(0, 1_000);
        saved.StoredGold.Should().BeInRange(0, 1_000);
    }

    [Test]
    public async Task An_open_storage_suspends_the_other_uses_of_the_bag()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown, Items = new[] { (Coin, 10L) } });
        await ItemTests.OpenStorageAsync(player);

        await BurstAsync(player, new[] { Wire.Frame(203, player.Item(Coin).Handle, 5), Wire.Frame(252, player.Item(Coin).Handle, (ushort)5) });
        player.Received(205).Should().BeEmpty();
        player.CountOf(Coin).Should().Be(10);

        player.Send(212, 0u, (byte)4, 0L);
        await Task.Delay(200);
        player.Send(203, player.Item(Coin).Handle, 5);
        (await player.ExpectAsync(205)).U8(11).Should().Be(1, "the window is closed");
    }

    /// <summary>The deposit and the exit in one write: what the exit saves must be what the deposit left.</summary>
    [Test]
    public async Task Leaving_in_the_middle_of_a_deposit_does_not_double_the_gold([Values] bool byTheLobby)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var player = await EnterAsync(new Setup { At = Places.DevaTown, Gold = 1_000, Items = new[] { (Coin, 10L) } });
            await ItemTests.OpenStorageAsync(player);
            var pile = player.Item(Coin).Handle;

            for (var i = 0; i < 4; i++) player.Send(Wire.Frame(212, 0u, (byte)2, 200L));
            player.Send(Wire.Frame(212, pile, (byte)0, 7L));
            if (byTheLobby)
            {
                player.Send(Wire.Frame(25));
                player.Mark();
                player.Send(Wire.Frame(23));
                for (var i = 0; i < 3; i++) player.Send(Wire.Frame(212, 0u, (byte)2, 50L));
                await player.ResultAsync(23);
            }

            await LeaveAsync(player);
            var saved = await Saved.OfAsync(player);
            (saved.Gold + saved.StoredGold, saved.InBag(Coin) + saved.InStorage(Coin)).Should().Be((1_000, 10));
        }
    }

    [Test]
    public async Task A_bag_opened_many_times_at_once_gives_its_content_once()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Bag, 1L) } });
        var bag = player.Item(Bag).Handle;

        await BurstAsync(player, Enumerable.Repeat(Wire.Frame(253, bag, player.Handle, new Pad(32)), 10));

        await LeaveAsync(player);
        var saved = await Saved.OfAsync(player);
        (saved.InBag(Bag), saved.InBag(InBag)).Should().Be((0, 5));
    }

    [Test]
    public async Task Nobody_carries_more_than_ten_billions()
    {
        const long most = 10_000_000_000;
        var seller = await EnterAsync(new Setup { At = Merchant, Gold = most, Items = new[] { (Potion, 2L) } });
        await NpcTests.OpenShopAsync(seller, 1007, Goods);
        (await seller.AskAsync(252, seller.Item(Potion).Handle, (ushort)1)).Should().Be(ResultCode.TooMuchMoney);

        var player = await EnterAsync(new Setup { At = Places.DevaTown, Gold = most });
        await ItemTests.OpenStorageAsync(player);
        player.Send(212, 0u, (byte)2, 1_000L);
        await player.UntilAsync(() => player.Gold == most - 1_000, "the deposit");
        player.Send(212, 0u, (byte)3, 1_000L);
        await player.UntilAsync(() => player.Gold == most, "the withdrawal");
        (await player.AskAsync(212, 0u, (byte)3, 1L)).Should().NotBe(ResultCode.Success);

        await LeaveAsync(player);
        await LeaveAsync(seller);
        var saved = await Saved.OfAsync(player);
        (saved.Gold, saved.StoredGold).Should().Be((most, 0));
        var sold = await Saved.OfAsync(seller);
        (sold.Gold, sold.InBag(Potion)).Should().Be((most, 2));
    }

    [Test]
    public async Task A_paid_article_is_taken_out_once()
    {
        var player = await EnterAsync();
        long article;
        await using (var db = GameWorld.Telecaster())
        {
            var owner = await db.Characters.SingleAsync(c => c.CharacterName == player.Name);
            var row = db.PaidItems.Add(new PaidItemEntity { AccountId = owner.AccountId, ItemCode = Coin, ItemCount = 5, RestItemCount = 5, ServerName = "" });
            await db.SaveChangesAsync();
            article = row.Entity.Id;
        }

        await BurstAsync(player, Enumerable.Repeat(Wire.Frame(10005, (uint)article, (ushort)5), 6)
            .Append(Wire.Frame(10005, (uint)article, ushort.MaxValue)));

        await LeaveAsync(player);
        (await Saved.OfAsync(player)).InBag(Coin).Should().Be(5);
        var thief = await EnterAsync();
        await BurstAsync(thief, new[] { Wire.Frame(10005, (uint)article, (ushort)1) });
        thief.CountOf(Coin).Should().Be(0);
    }

    [Test]
    public async Task One_cube_enchants_once()
    {
        const int sword = 101201, cube = 700102;
        var player = await EnterAsync(new Setup { Items = new[] { (sword, 1L), (cube, 1L) } });
        var mix = Wire.Frame(256, player.Item(sword).Handle, (ushort)1, (ushort)1, player.Item(cube).Handle, (ushort)1);
        var twice = Wire.Frame(256, player.Item(sword).Handle, (ushort)1, (ushort)2, player.Item(cube).Handle, (ushort)1, player.Item(cube).Handle, (ushort)1);

        await BurstAsync(player, new[] { twice }.Concat(Enumerable.Repeat(mix, 6)));

        await player.ReconnectAsync();
        (player.Item(sword).Enhance, player.CountOf(cube)).Should().Be(((byte)1, 0));
    }

    /// <summary>Sends everything in one go, then waits until the server has nothing more to say.</summary>
    internal static async Task BurstAsync(Player player, IEnumerable<byte[]> frames)
    {
        player.Mark();
        foreach (var frame in frames.ToArray()) player.Send(frame);
        await Task.Delay(400);
        await player.SettleAsync();
    }

    internal static Task LeaveAsync(params Player[] players) => Task.WhenAll(players.Select(p => p.DisconnectAsync()));
}
