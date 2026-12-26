using Navislamia.E2ETests.Infrastructure;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The ethereal durability: worn away by the blows, given back by the character's stone; and the equipment set.</summary>
public sealed class EtherealTests : Scenario
{
    private const int Weapon = 2011775, Armour = 201210101, Shield = 210210102, Helm = 220210101;

    [Test]
    public async Task The_stone_fills_one_item_or_everything_worn()
    {
        var players = await EnterAsync(Worn(1_000_000), Worn(0));
        var (player, other) = (players[0], players[1]);
        var armour = player.Item(Armour);

        (await player.AskAsync(263, other.Item(Weapon).Handle)).Should().NotBe(ResultCode.Success, "somebody else's sword");
        (await player.AskAsync(263, armour.Handle)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Item(Armour).Durability == 530_000, "the armour filled");
        await player.UntilAsync(() => player.Properties["ethereal_stone"] == 900_000, "the stone poured");

        player.Send(264, 1f);
        await player.UntilAsync(() => player.Item(Weapon).Durability == 830_000, "the weapon filled");
        await player.UntilAsync(() => player.Properties["ethereal_stone"] == 570_000, "the stone poured again");
        (await player.AskAsync(264, 50f)).Should().Be(ResultCode.InvalidArgument, "fifty times the maximum");
        (await player.AskAsync(263, other.Item(Armour).Handle)).Should().NotBe(ResultCode.Success);

        await player.ReconnectAsync();
        (player.Item(Armour).Durability, player.Item(Weapon).Durability, player.Properties["ethereal_stone"])
            .Should().Be((530_000, 830_000, 570_000));
    }

    [Test]
    public async Task The_same_points_are_not_poured_twice()
    {
        var player = await EnterAsync(Worn(210_000));
        player.Mark();
        for (var i = 0; i < 5; i++)
        {
            player.Send(263, player.Item(Armour).Handle);
            player.Send(263, player.Item(Weapon).Handle);
        }

        await player.SettleAsync();
        await player.ReconnectAsync();
        // 430 000 + 500 000 at the start.
        (player.Item(Armour).Durability + player.Item(Weapon).Durability + player.Properties["ethereal_stone"]).Should().Be(930_000 + 210_000);
        player.Properties["ethereal_stone"].Should().BeGreaterThanOrEqualTo(10_000, "one point stays in the stone");
    }

    [Test]
    public async Task Blows_wear_the_weapon_out()
    {
        var player = await EnterAsync(Worn(0) with { Admin = true, At = Places.DangerousGround() });
        var before = player.Item(Weapon).Durability;

        await player.FightAsync(player.NearestMonster(), () => player.Item(Weapon).Durability < before);
    }

    [Test]
    public async Task A_whole_set_is_put_on_in_one_gesture()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6700, 7720) }, new Setup { Admin = true, At = (6720, 7720) });
        foreach (var each in players)
        {
            await each.CommandAsync("/level 20");
            foreach (var item in new[] { Weapon, Shield, Armour, Helm }) await each.CommandAsync($"/item {item} 1");
        }

        var (player, other) = (players[0], players[1]);
        (await player.AskAsync(281, Set())).Should().Be(ResultCode.InvalidArgument, "nothing to wear");
        (await player.AskAsync(281, Set((0, other.Item(Weapon).Handle)))).Should().NotBe(ResultCode.Success, "somebody else's sword");
        other.Item(Weapon).Wear.Should().Be(-1);

        (await player.AskAsync(281, Set((0, player.Item(Weapon).Handle), (1, player.Item(Shield).Handle), (2, player.Item(Armour).Handle),
            (3, player.Item(Helm).Handle)))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => new[] { Weapon, Shield, Armour, Helm }.Select(i => (int)player.Item(i).Wear).SequenceEqual(new[] { 0, 1, 2, 3 }), "the set worn");

        await player.ReconnectAsync();
        player.Item(Helm).Wear.Should().Be(3);
    }

    private static object[] Set(params (int Slot, uint Handle)[] worn)
    {
        var handles = new object[24];
        for (var slot = 0; slot < 24; slot++) handles[slot] = worn.FirstOrDefault(w => w.Slot == slot).Handle;
        return handles;
    }

    /// <summary>A character of level 20 who wears a weapon and an armour both 10 points short or more.</summary>
    private static Setup Worn(int stone) => new()
    {
        Character = c =>
        {
            c.Lv = 20;
            c.EtherealStoneDurability = stone;
            foreach (var old in c.Items.Where(i => i.WearInfo is ItemWearType.Weapon or ItemWearType.Armor).ToArray()) c.Items.Remove(old);
            foreach (var (code, slot, durability) in new[] { (Weapon, ItemWearType.Weapon, 500_000), (Armour, ItemWearType.Armor, 430_000) })
            {
                var item = Player.NewItem(c, code);
                item.WearInfo = slot;
                item.EtherealDurability = durability;
                c.Items.Add(item);
            }
        },
    };
}
