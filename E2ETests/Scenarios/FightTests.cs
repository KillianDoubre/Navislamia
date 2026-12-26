using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What a blow carries besides its damage: two weapons, a second strike, an element, what is sent back or paid in mana.</summary>
public sealed class FightTests : Scenario
{
    private const int Sword = 101101, Shield = 301101, Helm = 2530020, Gloves = 303101, Boots = 304101;
    private const byte TwoWeapons = 4, TwoStrikes = 8;

    [Test]
    public async Task Two_swords_need_their_skill_and_strike_twice()
    {
        var player = await FighterAsync((Sword, 1L), (Sword, 1L));
        var swords = player.ItemsOf(Sword).ToArray();
        swords.Should().HaveCount(2);
        (await player.EquipAsync(swords[0], 0)).Should().Be(ResultCode.Success);

        // Without the skill the second sword takes the place of the first.
        (await player.EquipAsync(swords[1], 1)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Bag[swords[1].Handle].Wear == 0 && !player.Bag[swords[0].Handle].Worn, "one sword in hand");

        await player.CommandAsync("/learn 1181 1");
        (await player.EquipAsync(swords[0], 1)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Bag[swords[0].Handle].Wear == 1, "the second sword");
        player.Bag[swords[1].Handle].Wear.Should().Be(0);

        var blow = await BlowAsync(player);
        (blow.U8(20) & TwoWeapons).Should().NotBe(0);
        blow.U8(21).Should().BeOneOf((byte)2, (byte)4);
        blow.Length.Should().Be(22 + 61 * blow.U8(21));

        // The left weapon follows the right one to the bag.
        await player.AttackAsync(0);
        await player.SettleAsync();
        (await player.UnequipAsync(0)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Bag.Values.Where(i => i.Code == Sword).All(i => !i.Worn), "both hands empty");
        await player.ReconnectAsync();
        player.ItemsOf(Sword).Should().HaveCount(2).And.OnlyContain(i => !i.Worn);
    }

    [Test]
    public async Task A_double_strike_and_an_element_travel_with_the_blow()
    {
        var player = await FighterAsync();
        await player.CommandAsync("/buff 314133 10");
        await player.CommandAsync("/buff 2501 5");

        var blow = await BlowAsync(player, f => (f.U8(20) & TwoStrikes) != 0 && f.I32(22) > 0);
        blow.U8(21).Should().Be(2);
        blow.I32(22 + 9 + 4).Should().BeGreaterThan(0, "the fire of the state");
        Enumerable.Range(2, 5).Sum(e => blow.I32(22 + 9 + 4 * e)).Should().Be(0, "and no other element");
    }

    [Test]
    public async Task A_shield_of_mirrors_sends_the_blows_back_and_a_mana_shield_pays_them()
    {
        // Of the monsters' own level: far above it, every blow would miss.
        var player = await EnterAsync(new Setup { Admin = true, At = Places.DangerousGround() });
        await player.CommandAsync("/level 25");
        await player.CommandAsync("/buff 320010 10");
        var monster = player.NearestMonster();
        await player.FightAsync(monster);
        // Struck once, it fights on alone: the player's own blows would kill it too soon.
        player.Send(150, player.Handle);

        // The monster loses life on its own blow, and the number is shown.
        await player.ExpectAsync(509, f => f.U32(7) != player.Handle && f.I32(11) < 0 && f.U8(35) == 1, TimeSpan.FromSeconds(40),
            "its own strength sent back to the monster");

        await player.CommandAsync("/heal");
        await player.CommandAsync("/buff 147018 20");
        player.Mark();
        var mana = player.Mp;
        var paid = await player.ExpectAsync(101, f => f.U32(7) != player.Handle && f.U8(21) > 0 && f.I32(22 + 4) > 0,
            TimeSpan.FromSeconds(30), "a blow paid in mana");
        paid.I32(22 + 41).Should().BeLessThan((int)mana);
    }

    [Test]
    public async Task A_whole_set_is_put_on_at_once()
    {
        var player = await EnterAsync(new Setup
        {
            Items = new[] { (Sword, 1L), (Shield, 1L), (Helm, 1L), (Gloves, 1L), (Boots, 1L), (CoinCode, 5L), (101401, 1L) }
        });
        var before = player.Properties["max_hp"];

        // The rank of a handle is its slot; a wrong one is put where it belongs, and what cannot be worn stops nobody.
        var handles = new uint[24];
        handles[0] = player.Item(Sword).Handle;
        handles[1] = player.Item(Shield).Handle;
        handles[3] = player.Item(Helm).Handle;
        handles[5] = player.Item(Gloves).Handle;
        handles[4] = player.Item(Boots).Handle;
        handles[10] = player.Item(CoinCode).Handle;
        handles[11] = 987_654_321;
        handles[23] = player.Item(101401).Handle;
        (await player.AskAsync(281, handles.Cast<object>().ToArray())).Should().Be(ResultCode.Success);
        await player.SettleAsync();

        (player.Item(Sword).Wear, player.Item(Shield).Wear, player.Item(Helm).Wear, player.Item(Gloves).Wear, player.Item(Boots).Wear)
            .Should().Be((0, 1, 3, 4, 5));
        player.Item(CoinCode).Worn.Should().BeFalse();
        player.Item(101401).Worn.Should().BeFalse("its level is out of reach");
        player.Properties["max_hp"].Should().BeGreaterThanOrEqualTo(before);

        (await player.AskAsync(281, new uint[24].Cast<object>().ToArray())).Should().Be(ResultCode.InvalidArgument);
        (await player.AskAsync(281, 1u, 2u)).Should().Be(ResultCode.InvalidArgument, "a short frame");
        handles = new uint[24];
        handles[0] = player.Item(CoinCode).Handle;
        (await player.AskAsync(281, handles.Cast<object>().ToArray())).Should().Be(ResultCode.NotActable);

        // The set of somebody else.
        var thief = await EnterAsync();
        handles[0] = player.Item(Sword).Handle;
        (await thief.AskAsync(281, handles.Cast<object>().ToArray())).Should().NotBe(ResultCode.Success);
        player.Item(Sword).Wear.Should().Be(0);
    }

    [Test]
    public async Task A_healer_heals_the_party_around_and_nobody_else()
    {
        var ground = Places.Quiet();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { Admin = true, At = (ground.X + 20, ground.Y) },
            new Setup { Admin = true, At = (ground.X + 40, ground.Y) });
        var (healer, friend, stranger) = (players[0], players[1], players[2]);
        await Player.FormPartyAsync(healer, friend);
        await healer.CommandAsync("/level 50");
        await healer.CommandAsync($"/learn {PartyHeal} 1");
        foreach (var player in players)
        {
            await player.CommandAsync("/buff 4099 10");
            await player.UntilAsync(() => player.Hp < player.Properties["max_hp"], "something to heal");
        }

        Player.MarkAll(players);
        var (wound, other) = (friend.Hp, stranger.Hp);
        healer.Cast(PartyHeal, healer.Handle);
        var heal = await healer.ExpectAsync(401, f => f.U32(10) == healer.Handle && f.U16(7) == PartyHeal && f.U8(31) == 0,
            TimeSpan.FromSeconds(12), "the heal");
        var healed = Enumerable.Range(0, heal.U16(55)).Select(i => heal.U32(57 + 45 * i + 1)).ToArray();
        healed.Should().Contain(friend.Handle).And.NotContain(stranger.Handle);
        await friend.UntilAsync(() => friend.Hp > wound, "the friend's life");
    }

    // ------------------------------------------------------------------------------------------------- the gestures

    private const int CoinCode = 601001;

    /// <summary>The living allies of the party around the healer.</summary>
    private const int PartyHeal = 45508;

    private async Task<Player> FighterAsync(params (int, long)[] items)
    {
        // Made strong in a quiet place: a beginner does not live long enough there to type its first command.
        var player = await EnterAsync(new Setup { Admin = true, Items = items });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 120");
        var ground = Places.ToughGround();
        await player.WarpAsync(ground.X, ground.Y);
        return player;
    }

    private static async Task<byte[]> BlowAsync(Player player, Func<byte[], bool>? wanted = null)
    {
        bool Blow(byte[] f) => f.U16(4) == 101 && f.U32(7) == player.Handle && f.U8(21) > 0 && (wanted?.Invoke(f) ?? true);

        // The monster may wander off while the player comes: the client would follow it, so the test does.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var monster = player.NearestMonster();
            await player.WalkToAsync(monster, 15);
            player.Mark();
            await player.AttackAsync(monster.Handle);
            for (var i = 0; i < 60; i++)
            {
                if (player.Received(101).FirstOrDefault(Blow) is { } blow) return blow;
                await Task.Delay(100);
            }
        }

        throw new AssertionException($"{player.Name} never gave the blow. {player.Describe()}");
    }
}
