namespace Navislamia.E2ETests.Scenarios;

/// <summary>Enchanting and socketing.</summary>
public sealed class CraftingTests : Scenario
{
    private const int Sword = 101201, StrikeCube = 700102, Stone = 805101;

    [Test]
    public async Task A_weapon_and_a_strike_cube_give_a_stronger_weapon()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Sword, 1L), (StrikeCube, 3L) } });
        var sword = player.Item(Sword);

        // The first enchantments never fail.
        for (var level = 1; level <= 2; level++)
        {
            player.Mark();
            Mix(player, sword, (player.Item(StrikeCube).Handle, 1));
            var made = await player.ExpectAsync(257, what: "the result of the mix");

            made.I32(7).Should().Be(1);
            made.U32(11).Should().Be(sword.Handle);
            await player.UntilAsync(() => player.Bag[sword.Handle].Enhance == level && player.CountOf(StrikeCube) == 3 - level, $"the +{level}");
        }

        await player.ReconnectAsync();
        player.Item(Sword).Enhance.Should().Be(2);
    }

    [Test]
    public async Task Things_that_do_not_mix_are_refused_and_kept()
    {
        const int coin = 601001;
        var player = await EnterAsync(new Setup { Items = new[] { (Sword, 1L), (coin, 5L) } });

        player.Mark();
        Mix(player, player.Item(Sword), (player.Item(coin).Handle, 1));
        (await player.ResultAsync(256)).Should().NotBe(ResultCode.Success);

        (player.CountOf(Sword), player.CountOf(coin), player.Item(Sword).Enhance).Should().Be((1, 5, (byte)0));
    }

    [Test]
    public async Task A_soulstone_is_set_in_a_weapon_for_its_price()
    {
        var player = await EnterAsync(new Setup { At = SoulstoneTests.Shop, Gold = 5_000, Items = new[] { (Sword, 1L), (Stone, 2L) } });

        await SoulstoneTests.OpenAsync(player, SoulstoneTests.Craft, 259);
        (await player.AskAsync(260, player.Item(Sword).Handle, player.Item(Stone).Handle, 0u, 0u, 0u)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.CountOf(Stone) == 1 && player.Gold == 4_900, "the stone and the price");
        await using var database = GameWorld.Telecaster();
        var uid = player.Item(Sword).Handle;
        (await database.Items.FindAsync((long)uid))!.SocketItemIds[0].Should().Be(Stone);
    }

    private static void Mix(Player player, BagItem target, params (uint Handle, int Count)[] materials)
    {
        var fields = new List<object> { target.Handle, (ushort)1, (ushort)materials.Length };
        foreach (var (handle, count) in materials) { fields.Add(handle); fields.Add((ushort)count); }
        player.Send(256, fields.ToArray());
    }
}
