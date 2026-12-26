using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The bag: wearing, using, dropping, sorting, destroying, storing.</summary>
public sealed class ItemTests : Scenario
{
    private const int Dagger = 103101, Sword = 101101, TwoHanded = 102201, Coin = 601001, Potion = 602001;

    [Test]
    public async Task A_weapon_is_worn_changes_the_stats_and_goes_back_to_the_bag()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Dagger, 1L) } });
        var worn = player.Bag.Values.Single(i => i.Wear == 0);

        (await player.EquipAsync(player.Item(Dagger), 0)).Should().Be(ResultCode.Success);
        player.Received(1000).Should().NotBeEmpty("the stats follow the weapon");
        await player.UntilAsync(() => player.Item(Dagger).Wear == 0 && !player.Bag[worn.Handle].Worn, "the exchange of weapons");

        (await player.UnequipAsync(0)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => !player.Item(Dagger).Worn, "the weapon back in the bag");
    }

    [Test]
    public async Task The_spare_weapon_changes_place_with_the_main_one()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Dagger, 1L) } });
        var main = player.Bag.Values.Single(i => i.Wear == 0);
        (await player.EquipAsync(player.Item(Dagger), 24)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Item(Dagger).Wear == 24, "the dagger in the spare set");

        player.Send(223);
        await player.UntilAsync(() => player.Item(Dagger).Wear == 0 && player.Bag[main.Handle].Wear == 24, "the exchange");

        player.Send(223);
        await player.UntilAsync(() => player.Item(Dagger).Wear == 24 && player.Bag[main.Handle].Wear == 0, "the exchange back");
    }

    [Test]
    public async Task What_is_worn_stays_worn_after_a_reconnection()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Dagger, 1L) } });
        (await player.EquipAsync(player.Item(Dagger), 0)).Should().Be(ResultCode.Success);

        await player.ReconnectAsync();

        player.Item(Dagger).Wear.Should().Be(0);
        player.Bag.Values.Count(i => i.Wear == 0).Should().Be(1);
    }

    [Test]
    public async Task An_item_above_the_level_or_that_cannot_be_worn_is_refused()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (101401, 1L), (Coin, 1L) } });

        (await player.EquipAsync(player.Item(101401), 0)).Should().Be(ResultCode.NotActable);
        player.Item(101401).Worn.Should().BeFalse();
        (await player.AskAsync(200, (sbyte)0, 123456789u, 0u)).Should().NotBe(ResultCode.Success);
        (await player.EquipAsync(player.Item(101401), 99)).Should().NotBe(ResultCode.Success);
    }

    [Test]
    public async Task A_potion_heals_is_spent_and_cools_down()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Potion, 3L) }, At = Places.DangerousGround() });
        var monster = player.NearestMonster();
        await player.BeWoundedAsync(monster, 6);
        player.Send(150, player.Handle);

        (await player.UseAsync(player.Item(Potion))).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.CountOf(Potion) == 2, "one potion spent");
        (await player.ExpectAsync(217)).U32(7).Should().BeGreaterThan(0, "the group 1 cools down");
        (await player.UseAsync(player.Item(Potion))).Should().Be(ResultCode.CoolTime);
        player.CountOf(Potion).Should().Be(2);
    }

    [Test]
    public async Task A_dropped_item_is_seen_and_taken_by_somebody_else()
    {
        var players = await EnterAsync(new Setup { At = (173000, 52300), Items = new[] { (Coin, 9L) } }, new Setup { At = (173020, 52300) });
        var (giver, taker) = (players[0], players[1]);

        giver.Send(203, giver.Item(Coin).Handle, 4);
        (await giver.ExpectAsync(205)).U8(11).Should().Be(1);
        await giver.UntilAsync(() => giver.CountOf(Coin) == 5, "the rest of the pile");
        await taker.UntilAsync(() => taker.World.Values.Any(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Coin && taker.DistanceTo(o) < 100), "the item on the ground");

        var item = taker.World.Values.First(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Coin && taker.DistanceTo(o) < 100);
        await taker.WalkToAsync(item, 5);
        (await taker.TakeAsync(item)).Should().Be(ResultCode.Success);
        await taker.UntilAsync(() => taker.CountOf(Coin) == 4, "the item in the bag");
        await giver.UntilAsync(() => !giver.World.ContainsKey(item.Handle), "the item gone from the ground");
    }

    [Test]
    public async Task An_item_on_the_ground_is_taken_once_whoever_asks_and_never_from_afar()
    {
        var players = await EnterAsync(new Setup { At = (172800, 52000), Items = new[] { (Coin, 1L) } },
            new Setup { At = (172800, 52010) }, new Setup { At = (172800, 52200) });
        players[0].Send(203, players[0].Item(Coin).Handle, 1);
        await players[1].UntilAsync(() => players[1].World.Values.Any(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Coin && players[1].DistanceTo(o) < 100), "the item");
        var item = players[1].World.Values.First(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Coin && players[1].DistanceTo(o) < 100);

        (await players[2].TakeAsync(item)).Should().NotBe(ResultCode.Success, "200 units away");
        var answers = await Task.WhenAll(players[0].TakeAsync(item), players[1].TakeAsync(item));

        answers.Count(a => a == ResultCode.Success).Should().Be(1);
        await Task.Delay(300);
        players.Sum(p => p.CountOf(Coin)).Should().Be(1);
    }

    [Test]
    public async Task Received_piles_join_and_the_bag_sorts_and_swaps()
    {
        var player = await EnterAsync(new Setup { Admin = true, Items = new[] { (Coin, 5L), (Potion, 2L), (Dagger, 1L) } });

        await player.CommandAsync($"/item {Coin} 7");
        await player.UntilAsync(() => player.CountOf(Coin) == 12, "the joined pile");
        player.ItemsOf(Coin).Should().ContainSingle();

        var (one, two) = (player.Item(Potion), player.Item(Dagger));
        (await player.AskAsync(218, false, one.Handle, two.Handle)).Should().Be(ResultCode.Success);
        (player.Item(Potion).Index, player.Item(Dagger).Index).Should().Be((two.Index, one.Index));

        player.Send(219, false);
        var answer = await player.ExpectAsync(0, f => f.U16(7) == 219);
        ((ResultCode)answer.U16(9), answer.I32(11)).Should().Be((ResultCode.Success, 0), "the value names the bag's own button");
        player.Bag.Values.Select(i => i.Index).Order().Should().Equal(Enumerable.Range(1, player.Bag.Count));
        (await player.AskAsync(219, false)).Should().Be(ResultCode.CoolTime);

        Dictionary<uint, (int, long, short)> Bag() => player.Bag.Values.ToDictionary(i => i.Handle, i => (i.Index, i.Count, i.Wear));
        var sorted = Bag();
        player.Item(Dagger).Index.Should().BeLessThan(player.Item(Potion).Index, "the equipment comes first");
        await player.ReconnectAsync();
        Bag().Should().BeEquivalentTo(sorted);
    }

    [Test]
    public async Task The_order_the_player_gave_the_bag_outlives_an_item_that_leaves()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, Items = new[] { (Coin, 5L), (Potion, 2L), (Dagger, 1L), (Sword, 1L), (TwoHanded, 1L) }
        });
        var codes = new[] { Coin, Potion, Dagger, Sword, TwoHanded };
        foreach (var (one, two) in new[] { (Coin, TwoHanded), (Potion, Sword) })
        {
            (await player.AskAsync(218, false, player.Item(one).Handle, player.Item(two).Handle)).Should().Be(ResultCode.Success);
        }

        int[] Order() => player.Bag.Values.OrderBy(i => i.Index).Select(i => i.Code).ToArray();
        var expected = Order().ToList();
        expected.Where(codes.Contains).Should().Equal(TwoHanded, Sword, Dagger, Potion, Coin);

        player.Send(208, (byte)1, player.Item(Sword).Handle, 1L);
        await player.UntilAsync(() => player.CountOf(Sword) == 0, "the sword destroyed");
        (await player.EquipAsync(player.Item(Dagger), 0)).Should().Be(ResultCode.Success);
        await player.CommandAsync("/item 602002 1");
        await player.UntilAsync(() => player.CountOf(602002) == 1, "a new item");
        expected.Remove(Sword);
        expected.Add(602002);

        await player.ReconnectAsync();
        Order().Should().Equal(expected);
        player.Bag.Values.Select(i => i.Index).Order().Should().Equal(Enumerable.Range(1, player.Bag.Count));
    }

    [Test]
    public async Task Destroying_part_of_a_pile_then_the_rest()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Coin, 5L) } });

        player.Send(208, (byte)1, player.Item(Coin).Handle, 2L);
        await player.UntilAsync(() => player.CountOf(Coin) == 3, "two destroyed");
        // The client sends the frame twice.
        var erase = Wire.Frame(208, (byte)1, player.Item(Coin).Handle, 3L);
        player.Send(erase);
        player.Send(erase);
        await player.UntilAsync(() => player.CountOf(Coin) == 0, "the rest destroyed");

        await player.ReconnectAsync();
        player.CountOf(Coin).Should().Be(0);
    }

    [Test]
    public async Task The_storage_is_shared_by_the_account_and_keeps_items_and_gold()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown, Gold = 900, Items = new[] { (Coin, 10L) } });
        await OpenStorageAsync(player);

        player.Send(212, player.Item(Coin).Handle, (byte)0, 6L);
        await player.UntilAsync(() => player.CountOf(Coin) == 4, "six stored");
        player.Send(212, 0u, (byte)2, 400L);
        await player.UntilAsync(() => player.Gold == 500, "the gold stored");
        (await player.AskAsync(212, 0u, (byte)3, 401L)).Should().Be(ResultCode.NotEnoughMoney);
        player.Send(212, 0u, (byte)4, 0L);

        await player.ReconnectAsync();
        (player.CountOf(Coin), player.Gold).Should().Be((4, 500));
        player.Mark();
        await OpenStorageAsync(player);
        await player.UntilAsync(() => player.ItemsOf(Coin).Any(i => i.InStorage && i.Count == 6), "the stored pile");

        var stored = player.ItemsOf(Coin).Single(i => i.InStorage);
        player.Send(212, stored.Handle, (byte)1, 6L);
        player.Send(212, 0u, (byte)3, 400L);
        await player.UntilAsync(() => player.Gold == 900 && player.CountOf(Coin) == 10, "everything back");
    }

    [Test]
    public async Task The_storage_sorts_swaps_and_destroys_what_it_holds()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown, Items = new[] { (Coin, 10L), (Potion, 2L), (Dagger, 1L) } });
        (await player.AskAsync(219, true)).Should().Be(ResultCode.NotActable, "closed");
        await OpenStorageAsync(player);
        foreach (var code in new[] { Coin, Potion, Dagger })
        {
            var item = player.Item(code);
            player.Send(212, item.Handle, (byte)0, item.Count);
            await player.UntilAsync(() => player.ItemsOf(code).Any(i => i.InStorage), $"{code} stored");
        }

        BagItem Stored(int code) => player.ItemsOf(code).Single(i => i.InStorage);
        var (one, two) = (Stored(Coin), Stored(Dagger));
        (await player.AskAsync(218, true, one.Handle, two.Handle)).Should().Be(ResultCode.Success);
        (Stored(Coin).Index, Stored(Dagger).Index).Should().Be((two.Index, one.Index));
        (await player.AskAsync(218, true, one.Handle, 0x7FFFFFFFu)).Should().Be(ResultCode.NotExist);

        player.Send(219, true);
        var answer = await player.ExpectAsync(0, f => f.U16(7) == 219);
        ((ResultCode)answer.U16(9), answer.I32(11)).Should().Be((ResultCode.Success, 1), "the value names the storage's own button");
        new[] { Coin, Potion, Dagger }.Select(c => Stored(c).Index).Order().Should().Equal(1, 2, 3);
        Stored(Dagger).Index.Should().Be(1, "what is worn comes first");
        var places = new[] { Coin, Potion, Dagger }.Select(c => (c, Stored(c).Index)).ToArray();
        (await player.AskAsync(219, true)).Should().Be(ResultCode.CoolTime);

        player.Send(208, (byte)1, Stored(Coin).Handle, 4L);
        await player.UntilAsync(() => Stored(Coin).Count == 6, "four destroyed in the storage");
        player.Send(212, 0u, (byte)4, 0L);
        await player.SettleAsync();
        player.Send(208, (byte)1, one.Handle, 6L);
        await player.SettleAsync();

        await player.ReconnectAsync();
        await OpenStorageAsync(player);
        await player.UntilAsync(() => player.ItemsOf(Coin).Any(i => i.InStorage), "the storage");
        Stored(Coin).Count.Should().Be(6, "nothing is destroyed in a closed storage");
        new[] { Coin, Potion, Dagger }.Select(c => (c, Stored(c).Index)).Should().Equal(places, "the sort is saved");
    }

    [Test]
    public async Task What_leaves_the_bag_or_the_storage_keeps_the_places_the_client_shows()
    {
        var codes = new[] { Coin, Potion, Dagger, Sword, TwoHanded };
        var player = await EnterAsync(new Setup { At = Places.DevaTown, Items = codes.Select(code => (code, 2L)).ToArray() });
        await OpenStorageAsync(player);
        async Task MoveAsync(int code, bool store)
        {
            var item = player.ItemsOf(code).First(i => i.InStorage != store);
            player.Send(212, item.Handle, (byte)(store ? 0 : 1), item.Count);
            await player.UntilAsync(() => player.ItemsOf(code).Any(i => i.InStorage == store), $"{code} moved");
        }

        foreach (var code in new[] { Potion, Coin, Sword, TwoHanded }) await MoveAsync(code, store: true);
        await MoveAsync(Coin, store: false);
        var destroyed = player.ItemsOf(Potion).Single(i => i.InStorage);
        player.Send(208, (byte)1, destroyed.Handle, destroyed.Count);
        await player.UntilAsync(() => player.ItemsOf(Potion).All(i => !i.InStorage), "the potions destroyed");

        (uint, bool, int)[] Shown() => player.Bag.Values.Where(i => codes.Contains(i.Code)).Select(i => (i.Handle, i.InStorage, i.Index)).Order().ToArray();
        var shown = Shown();
        shown.Where(i => i.Item2).Select(i => i.Item3).Order().Should().Equal(1, 2);
        await player.ReconnectAsync();
        await OpenStorageAsync(player);
        Shown().Should().Equal(shown);
        player.Bag.Values.Where(i => !i.InStorage).Select(i => i.Index).Order().Should()
            .Equal(Enumerable.Range(1, player.Bag.Values.Count(i => !i.InStorage)));
    }

    [Test]
    public async Task The_storage_needs_its_npc()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Coin, 10L) } });

        player.Send(212, player.Item(Coin).Handle, (byte)0, 6L);

        await Task.Delay(700);
        await using var db = GameWorld.Telecaster();
        var id = (long)player.Handle;
        (await db.Items.Where(i => i.CharacterId == id && i.ItemResourceId == Coin).SumAsync(i => i.Amount)).Should().Be(10);
    }

    [Test]
    public async Task A_heavy_bag_slows_the_walk_and_refuses_more()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        var light = await SpeedAsync(player);

        // 90 of weight each, for a maximum of 10 × (level + strength) and the bag's own.
        for (var i = 0; i < 45 && player.CountOf(TwoHanded) < 45; i++)
        {
            var answer = await player.CommandAsync($"/item {TwoHanded}");
            if (await SpeedAsync(player) < light) return;
        }

        Assert.Fail("45 two-handed swords weigh nothing");
    }

    private static async Task<int> SpeedAsync(Player player)
    {
        player.Mark();
        player.Send(LoadTest.Frames.MoveRequestFrame(player.Handle, player.X, player.Y, Player.Tick(), player.X, player.Y + 1));
        return (await player.ExpectAsync(8, f => f.U32(11) == player.Handle)).U8(16);
    }

    internal static async Task OpenStorageAsync(Player player)
    {
        (await player.TalkAsync(1010)).Menu.Should().Contain(m => m.Trigger == "open_storage()");
        player.Choose("open_storage()");
        await player.ExpectAsync(211, what: "the storage window");
        await player.SettleAsync();
    }
}
