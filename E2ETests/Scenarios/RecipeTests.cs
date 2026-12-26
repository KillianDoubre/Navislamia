using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The recipes of the crafting window: one of each kind the 7.3 items can play.</summary>
public sealed class RecipeTests : Scenario
{
    private const int Sword = 101201, TwoHanded = 107101, Belt = 305201, Charm = 403100, Blade = 2011775;
    private const int Cube = 800003;
    private const uint Bound = 0x8000_0000, Failed = 1u << 3, Charged = 1u << 30;

    [Test]
    public async Task The_level_of_an_item_is_set_or_raised()
    {
        const int growth = 3702201, dust = 804000, raiser = 950001;
        var player = await EnterAsync(Holding((Sword, 1, null), (growth, 2, null), (dust, 1, i => i.Level = 6), (raiser, 1, null)));

        await MadeAsync(player, player.Item(Sword), (growth, 1));
        await player.UntilAsync(() => player.Item(Sword).Level == 10, "the level given");
        player.CountOf(growth).Should().Be(1);

        await MadeAsync(player, player.Item(dust), (raiser, 1));
        await player.UntilAsync(() => player.Item(dust).Level == 7, "one level more");

        await player.ReconnectAsync();
        (player.Item(Sword).Level, player.Item(dust).Level).Should().Be((10, 7));
    }

    [Test]
    public async Task Two_things_make_a_third()
    {
        const int cube = 700102, essence = 950004, strongCube = 700107, set = 2000514;
        var parts = new[] { 2000509, 2000510, 2000511, 2000512, 2000513 };
        var player = await EnterAsync(new Setup { Items = parts.Append(cube).Append(essence).Select(code => (code, 1L)).ToArray() });

        await MadeAsync(player, null, (essence, 1), (cube, 1));
        await player.UntilAsync(() => player.CountOf(strongCube) == 1 && player.CountOf(cube) == 0 && player.CountOf(essence) == 0, "the cube made");

        await RefusedAsync(player, null, parts.Take(4).Select(code => (code, 1)).ToArray());
        await MadeAsync(player, null, parts.Select(code => (code, 1)).ToArray());
        await player.UntilAsync(() => player.CountOf(set) == 1 && parts.All(code => player.CountOf(code) == 0), "the set made");
    }

    [Test]
    public async Task A_box_gives_one_of_its_things()
    {
        const int key = 2010414;
        var player = await EnterAsync(new Setup { Items = new[] { (Cube, 1L), (key, 1L) } });

        await MadeAsync(player, player.Item(Cube), (key, 1));

        await player.UntilAsync(() => player.CountOf(key) == 0 && new[] { 2010418, 2010419, 2010420, 2010421 }.Sum(player.CountOf) > 0, "one of the four");
    }

    [Test]
    public async Task A_charm_is_loaded_and_emptied_again()
    {
        const int dust = 804000, empty = 800002;
        var player = await EnterAsync(Holding((Charm, 1, i => i.Level = 5), (empty, 1, null)));

        // Taken out: the dust leaves with the level of the charm.
        await MadeAsync(player, player.Item(Charm), (empty, 1));
        await player.UntilAsync(() => player.CountOf(dust) == 1 && (player.Item(Charm).Flag & Charged) != 0, "the dust taken out");
        (player.Item(dust).Level, player.Item(Charm).Level).Should().Be((5, 1));

        // Put back in.
        await MadeAsync(player, player.Item(Charm), (dust, 1));
        await player.UntilAsync(() => player.CountOf(dust) == 0 && (player.Item(Charm).Flag & Charged) == 0, "the dust put back");
        player.Item(Charm).Level.Should().Be(5);
    }

    [Test]
    public async Task An_enchanted_weapon_is_broken_up_and_a_failed_one_mended()
    {
        const int breaker = 700502, strike = 700102, powder = 950070;
        var player = await EnterAsync(Holding((Sword, 1, i => i.Enhance = 4), (Cube, 2, null), (breaker, 2, null), (powder, 1, null),
            (TwoHanded, 1, i => { i.Enhance = 6; i.Flag = (ItemFlag)Failed; })));

        await MadeAsync(player, player.Item(TwoHanded), (powder, 1));
        await player.UntilAsync(() => (player.Item(TwoHanded).Flag & Failed) == 0, "the failure forgotten");
        player.Item(TwoHanded).Enhance.Should().Be(6);

        await MadeAsync(player, player.Item(Cube), (Sword, 1), (breaker, 1));
        await player.UntilAsync(() => player.CountOf(strike) == 2 && player.CountOf(Sword) == 0, "half its enhancement in cubes");
    }

    [Test]
    public async Task A_powder_keeps_the_weapon_when_the_enchantment_fails()
    {
        const int strike = 700102, powder = 950020;
        var player = await EnterAsync(Holding((Sword, 1, i => i.Enhance = 6), (strike, 12, null), (powder, 12, null)));

        for (var i = 0; i < 12; i++)
        {
            var before = player.Item(Sword).Enhance;
            await SentAsync(player, player.Item(Sword), (strike, 1), (powder, 1));
            await player.UntilAsync(() => player.CountOf(strike) == 11 - i, "the cube spent");
            await player.SettleAsync();
            player.CountOf(Sword).Should().Be(1);
            ((int)player.Item(Sword).Enhance).Should().BeOneOf(new[] { before + 1, (before * 5 + 5) / 10 }, "one more, or half of it");
            (player.Item(Sword).Flag & Failed).Should().Be(0u);
        }
    }

    [Test]
    public async Task An_element_is_set_then_tempered()
    {
        const int wind = 801301, temper = 801313;
        var player = await EnterAsync(new Setup { Items = new[] { (Sword, 1L), (107201, 1L), (wind, 2L), (temper, 1L) } });

        await MadeAsync(player, player.Item(Sword), (wind, 1));
        var row = await RowAsync(player, Sword);
        ((int)row.ElementalEffectType).Should().Be(5);
        row.ElementalEffectExpireTime.Should().BeCloseTo(DateTime.UtcNow.AddDays(30), TimeSpan.FromMinutes(5));

        // Tempering needs an element first.
        await RefusedAsync(player, player.Item(107201), (temper, 1));
        await MadeAsync(player, player.Item(107201), (wind, 1));
    }

    [Test]
    public async Task A_socket_is_opened_in_a_belt()
    {
        const int opener = 491003;
        var player = await EnterAsync(Holding((Belt, 1, i => i.SocketItemIds = new long[] { 3, 0, 0, 0 }), (opener, 1, null)));

        await MadeAsync(player, player.Item(Belt), (opener, 1));

        (await RowAsync(player, Belt)).SocketItemIds[0].Should().Be(4);
        player.CountOf(opener).Should().Be(0);
    }

    [Test]
    public async Task Old_weapons_feed_the_stone_and_the_stone_feeds_a_weapon()
    {
        var player = await EnterAsync(Holding((Sword, 1, null), (Blade, 1, i => i.EtherealDurability = 500_000)) with { });
        var stone = player.Properties["ethereal_stone"];

        await SentAsync(player, null, (Sword, 1));
        await player.UntilAsync(() => player.Properties["ethereal_stone"] == stone + 30_200, "the price of the sword in the stone");
        player.CountOf(Sword).Should().Be(0);

        await MadeAsync(player, player.Item(Blade));
        await player.UntilAsync(() => player.Item(Blade).Durability == 530_000, "three points back");
        await player.UntilAsync(() => player.Properties["ethereal_stone"] == stone + 200, "taken from the stone");
    }

    [Test]
    public async Task A_worn_out_weapon_recovers_at_the_cost_of_its_twin()
    {
        var blades = Enumerable.Range(0, 21).Select(n => ValueTuple.Create<int, long, Action<ItemEntity>?>(Blade, 1L, i => i.EtherealDurability = n == 0 ? 0 : 830_000));
        var player = await EnterAsync(Holding(blades.ToArray()));
        var worn = player.Bag.Values.Single(i => i.Code == Blade && i.Durability == 0);

        // 45 chances in 100: twenty twins are enough all but once in a hundred thousand.
        for (var twins = 20; twins > 0 && player.Bag[worn.Handle].Durability == 0; twins--)
        {
            var twin = player.Bag.Values.First(i => i.Code == Blade && i.Handle != worn.Handle);
            player.Mark();
            Send(player, worn, (twin.Handle, 1));
            await player.ExpectAsync(257);
            await player.UntilAsync(() => !player.Bag.ContainsKey(twin.Handle), "the twin spent");
            await player.SettleAsync();
        }

        player.Bag[worn.Handle].Durability.Should().Be(830_000 * 45 / 100 + 10_000);
    }

    [Test]
    public async Task Two_cards_of_a_creature_make_a_stronger_one()
    {
        const int card = 540014, mixer = 710001;
        var player = await EnterAsync(new Setup
        {
            Creatures = new[] { new Creature(2101, card, Level: 60), new Creature(2101, card, Level: 60) },
            Items = new[] { (mixer, 2L) }
        });
        var cards = player.Bag.Values.Where(i => i.Code == card && (i.Flag & Bound) != 0).ToArray();
        cards.Should().HaveCount(2);

        // Neither may be in the formation.
        player.Mark();
        Send(player, cards[0], (cards[1].Handle, 1), (player.Item(mixer).Handle, 1));
        (await player.ResultAsync(256)).Should().NotBe(ResultCode.Success);

        player.Send(303, (byte)0, 0u, 0u, 0u, 0u, 0u, 0u);
        await player.SettleAsync();
        player.Mark();
        Send(player, cards[0], (cards[1].Handle, 1), (player.Item(mixer).Handle, 1));
        await player.ExpectAsync(257, what: "the result of the mix");
        await player.UntilAsync(() => !player.Bag.ContainsKey(cards[1].Handle) && player.CountOf(mixer) == 1, "the second card spent");
        await player.SettleAsync();
        ((int)player.Bag[cards[0].Handle].Enhance).Should().BeInRange(0, 1);

        await player.ReconnectAsync();
        player.Bag.Values.Count(i => i.Code == card).Should().Be(1);
    }

    [Test]
    public async Task A_burst_of_the_same_mix_makes_one_thing()
    {
        const int cube = 700102, essence = 950004, strongCube = 700107;
        var player = await EnterAsync(new Setup { Items = new[] { (cube, 1L), (essence, 1L) } });
        var mix = Wire.Frame(256, 0u, (ushort)0, (ushort)2, player.Item(essence).Handle, (ushort)1, player.Item(cube).Handle, (ushort)1);

        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(mix, 12));
        await player.ReconnectAsync();

        (player.CountOf(strongCube), player.CountOf(cube), player.CountOf(essence)).Should().Be((1, 0, 0));
    }

    // -------------------------------------------------------------------------------------------------- the gestures

    private static Setup Holding(params (int Code, long Count, Action<ItemEntity>? Shape)[] items) => new()
    {
        Character = c =>
        {
            foreach (var (code, count, shape) in items)
            {
                var item = Player.NewItem(c, code);
                item.Amount = count;
                shape?.Invoke(item);
                c.Items!.Add(item);
            }
        }
    };

    private static void Send(Player player, BagItem? target, params (uint Handle, int Count)[] materials)
    {
        var fields = new List<object> { target?.Handle ?? 0u, (ushort)(target is null ? 0 : 1), (ushort)materials.Length };
        foreach (var (handle, count) in materials)
        {
            fields.Add(handle);
            fields.Add((ushort)count);
        }

        player.Send(256, fields.ToArray());
    }

    private static Task SentAsync(Player player, BagItem? target, params (int Code, int Count)[] materials)
    {
        player.Mark();
        Send(player, target, materials.Select(m => (player.Item(m.Code).Handle, m.Count)).ToArray());
        return Task.CompletedTask;
    }

    /// <summary>Mixes and waits for the window to announce a success.</summary>
    private static async Task MadeAsync(Player player, BagItem? target, params (int Code, int Count)[] materials)
    {
        await SentAsync(player, target, materials);
        (await player.ExpectAsync(257, what: "the result of the mix")).I32(7).Should().BeGreaterThan(0, "the mix succeeds");
    }

    private static async Task RefusedAsync(Player player, BagItem? target, params (int Code, int Count)[] materials)
    {
        var before = materials.Select(m => player.CountOf(m.Code)).ToArray();
        await SentAsync(player, target, materials);
        (await player.ResultAsync(256)).Should().NotBe(ResultCode.Success);
        materials.Select(m => player.CountOf(m.Code)).Should().Equal(before);
    }

    private static async Task<ItemEntity> RowAsync(Player player, int code)
    {
        await player.SettleAsync();
        var id = player.Item(code).Handle;
        await using var db = GameWorld.Telecaster();
        return await db.Items.AsNoTracking().SingleAsync(i => i.Id == id);
    }
}
