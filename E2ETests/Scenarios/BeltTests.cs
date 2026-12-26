using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The cards on the belt (214, 215, 216): which ones go on, what they give, and what takes them off.</summary>
public sealed class BeltTests : Scenario
{
    private const int Belt = 305000, SmallBelt = 305201;
    private const sbyte BeltSlot = 6;

    /// <summary>Boss cards of +10 strength and of +10 vitality.</summary>
    private const int StrengthCard = 307001, VitalityCard = 307005;

    /// <summary>A boss card of level 50 that grants 3201 +2.</summary>
    private const int HealingCard = 307014, Heal = 3201;

    /// <summary>A creature card, and a passive that gives 19 % strength from the belt.</summary>
    private const int Form = 2101, Card = 540014, StrengthFromTheBelt = 40566;

    [Test]
    public async Task A_boss_card_gives_its_stats_while_it_is_on_the_belt()
    {
        var player = await BeltedAsync();
        await GiveAsync(player, StrengthCard);
        await GiveAsync(player, VitalityCard);
        var (strength, vitality) = (Strength(player), Vitality(player));
        var card = player.Item(StrengthCard);

        await PutOnAsync(player, 4, card);

        Strength(player).Should().Be(strength + 10);
        (await player.AskAsync(214, (sbyte)5, player.Item(VitalityCard).Handle)).Should().Be(ResultCode.AccessDenied, "one boss card at a time");
        (await player.AskAsync(214, (sbyte)5, card.Handle)).Should().Be(ResultCode.AccessDenied, "it is on already");

        await player.ReconnectAsync();
        OnBelt(player)[4].Should().Be(card.Handle, "kept");
        Strength(player).Should().Be(strength + 10);

        await TakeOffAsync(player, 4);
        Strength(player).Should().Be(strength);
        await PutOnAsync(player, 0, player.Item(VitalityCard));
        Vitality(player).Should().Be(vitality + 10);
    }

    [Test]
    public async Task Taking_the_belt_off_empties_it()
    {
        var player = await BeltedAsync();
        await GiveAsync(player, StrengthCard);
        var strength = Strength(player);
        await PutOnAsync(player, 0, player.Item(StrengthCard));

        (await player.UnequipAsync(BeltSlot)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => OnBelt(player).All(card => card == 0), "an empty belt");
        await player.SettleAsync();
        Strength(player).Should().Be(strength);
        (await player.AskAsync(214, (sbyte)0, player.Item(StrengthCard).Handle)).Should().Be(ResultCode.AccessDenied, "no belt, no slot");

        (await player.EquipAsync(player.Item(Belt), BeltSlot)).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        Strength(player).Should().Be(strength, "its cards do not come back by themselves");
    }

    [Test]
    public async Task A_belt_has_only_its_own_slots_and_takes_only_cards()
    {
        var player = await BeltedAsync(SmallBelt);
        await GiveAsync(player, StrengthCard);
        await GiveAsync(player, HealingCard);
        await player.CommandAsync("/item 602001 1");
        var card = player.Item(StrengthCard).Handle;

        foreach (var slot in new sbyte[] { 1, 5, 6, 127, -1, -128 })
            (await player.AskAsync(214, slot, card)).Should().NotBe(ResultCode.Success, $"slot {slot}");
        (await player.AskAsync(214, (sbyte)0, player.Item(602001).Handle)).Should().Be(ResultCode.AccessDenied, "a potion");
        (await player.AskAsync(214, (sbyte)0, player.Item(SmallBelt).Handle)).Should().Be(ResultCode.AccessDenied, "the belt itself");
        (await player.AskAsync(214, (sbyte)0, player.Item(HealingCard).Handle)).Should().Be(ResultCode.AccessDenied, "a card of level 50");
        (await player.AskAsync(214, (sbyte)0, 0x7FFF_FFF0u)).Should().Be(ResultCode.NotExist);

        await PutOnAsync(player, 0, player.Item(StrengthCard));
        foreach (var slot in new sbyte[] { 1, 6, -1, 127 })
        {
            player.Mark();
            player.Send(215, slot);
            (await player.ExpectAsync(216)).U32(7).Should().Be(card, $"slot {slot} has nothing to take off");
        }
    }

    [Test]
    public async Task The_card_of_another_player_does_not_go_on()
    {
        var players = await EnterAsync(new Setup { Admin = true, Items = new[] { (Belt, 1L) } }, new Setup { Admin = true });
        (await players[0].EquipAsync(players[0].Item(Belt), BeltSlot)).Should().Be(ResultCode.Success);
        await GiveAsync(players[1], StrengthCard);

        (await players[0].AskAsync(214, (sbyte)0, players[1].Item(StrengthCard).Handle)).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task A_card_on_the_belt_leaves_the_bag_by_no_way()
    {
        var player = await BeltedAsync();
        await GiveAsync(player, StrengthCard);
        var strength = Strength(player);
        var card = player.Item(StrengthCard).Handle;
        await PutOnAsync(player, 0, player.Item(StrengthCard));

        player.Send(203, card, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(0);
        await player.AskAsync(208, (byte)1, card, 1L);
        player.CountOf(StrengthCard).Should().Be(1);

        // On and off as fast as the client can write: whatever the end, the card is on the belt or on the ground, not both.
        var off = Wire.Frame(215, (sbyte)0);
        var on = Wire.Frame(214, (sbyte)0, card);
        var drop = Wire.Frame(203, card, 1);
        await CheatEconomyTests.BurstAsync(player, Enumerable.Range(0, 12).Select(i => (i % 3) switch { 0 => off, 1 => drop, _ => on }));
        await player.SettleAsync();
        await player.ReconnectAsync();

        var kept = player.CountOf(StrengthCard) == 1;
        var worn = OnBelt(player)[0] != 0;
        (worn && !kept).Should().BeFalse("a card that left the bag is on no belt");
        Strength(player).Should().Be(worn ? strength + 10 : strength);
    }

    [Test]
    public async Task A_boss_card_grants_its_skill_and_takes_it_back()
    {
        var player = await BeltedAsync();
        await player.CommandAsync("/level 50");
        await GiveAsync(player, HealingCard);

        player.Mark();
        await PutOnAsync(player, 0, player.Item(HealingCard));
        Added(await player.ExpectAsync(404, what: "the skills granted")).Should().Contain((Heal, 2));
        player.Mark();
        player.Cast(Heal, player.Handle, 2);
        (await player.CastErrorAsync(Heal)).Should().Be(ResultCode.Success, "granted at level 2");

        player.Mark();
        await TakeOffAsync(player, 0);
        Added(await player.ExpectAsync(404, what: "the skills taken back")).Should().Contain((Heal, -2));
        await player.CommandAsync("/resetcd");
        player.Mark();
        player.Cast(Heal, player.Handle, 1);
        (await player.CastErrorAsync(Heal)).Should().NotBe(ResultCode.Success, "it never learned it");
    }

    [Test]
    public async Task The_creatures_of_the_belt_lend_their_strength_up_to_a_cap()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, Items = new[] { (Belt, 1L) },
            Creatures = new[]
            {
                new Creature(Form, Card, Skills: (StrengthFromTheBelt, 1)), new Creature(Form, Card, Skills: (StrengthFromTheBelt, 1)),
                new Creature(Form, Card, Enhance: 1)
            }
        });
        (await player.EquipAsync(player.Item(Belt), BeltSlot)).Should().Be(ResultCode.Success);
        (await player.AskAsync(214, (sbyte)0, player.ItemsOf(Card).First().Handle)).Should().Be(ResultCode.AccessDenied, "it is formed");
        player.Mark();
        player.Send(303, false, 0u, 0u, 0u, 0u, 0u, 0u);
        await player.ExpectAsync(303, f => f.U32(8) == 0, what: "an empty formation");
        await GiveAsync(player, StrengthCard);
        await PutOnAsync(player, 5, player.Item(StrengthCard));
        var strength = Strength(player);
        var plain = player.ItemsOf(Card).Where(c => c.Enhance == 0).ToArray();
        var better = player.ItemsOf(Card).Single(c => c.Enhance == 1);

        await PutOnAsync(player, 0, plain[0]);
        Strength(player).Should().BeInRange((int)(strength * 1.19) - 1, (int)(strength * 1.19) + 1);
        await PutOnAsync(player, 1, plain[1]);
        Strength(player).Should().BeInRange((int)(strength * 1.32) - 1, (int)(strength * 1.32) + 1, "30 % at most, and 1 % a card");

        (await player.AskAsync(214, (sbyte)3, better.Handle)).Should().Be(ResultCode.AccessDenied, "the fourth slot wants +2");
        await PutOnAsync(player, 2, better);

        // A creature is on the belt or in the formation.
        player.Mark();
        player.Send(303, false, plain[0].Handle, 0u, 0u, 0u, 0u, 0u);
        (await player.ExpectAsync(303)).U32(8).Should().Be(0u);
    }

    private async Task<Player> BeltedAsync(int belt = Belt)
    {
        var player = await EnterAsync(new Setup { Admin = true, Items = new[] { (belt, 1L) } });
        if (belt == SmallBelt) await player.CommandAsync("/level 20");
        (await player.EquipAsync(player.Item(belt), BeltSlot)).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        return player;
    }

    [Test]
    public async Task Four_cards_of_one_creature_make_a_stacker()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, Items = new[] { (Belt, 1L) },
            Creatures = new[] { 0, 0, 1, 2 }.Select(enhance => new Creature(Form, Card, Enhance: enhance)).ToArray()
        });
        (await player.EquipAsync(player.Item(Belt), BeltSlot)).Should().Be(ResultCode.Success);
        player.Mark();
        player.Send(303, false, 0u, 0u, 0u, 0u, 0u, 0u);
        await player.ExpectAsync(303, f => f.U32(8) == 0, what: "an empty formation");

        var cards = player.ItemsOf(Card).OrderBy(c => c.Enhance).ToArray();
        for (var slot = 0; slot < 4; slot++)
        {
            player.EverythingLines("@SYSTEM").Should().NotContain(l => l.Contains("Pet Stacker"));
            await PutOnAsync(player, (sbyte)slot, cards[slot]);
        }

        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.Contains("Pet Stacker")), "the title of the stacker");
    }

    private static async Task GiveAsync(Player player, int code)
    {
        await player.CommandAsync($"/item {code} 1");
        await player.UntilAsync(() => player.CountOf(code) > 0, $"the item {code}");
    }

    private static async Task PutOnAsync(Player player, sbyte slot, BagItem card)
    {
        player.Send(214, slot, card.Handle);
        await player.UntilAsync(() => OnBelt(player)[slot] == card.Handle, $"the card on slot {slot}");
        await player.SettleAsync();
    }

    private static async Task TakeOffAsync(Player player, sbyte slot)
    {
        player.Send(215, slot);
        await player.UntilAsync(() => OnBelt(player)[slot] == 0, $"slot {slot} empty");
        await player.SettleAsync();
    }

    private static uint[] OnBelt(Player player) => player.Everything(216).LastOrDefault() is { } frame
        ? Enumerable.Range(0, 6).Select(slot => frame.U32(7 + slot * 4)).ToArray() : new uint[6];

    private static IEnumerable<(int Skill, int Level)> Added(byte[] frame) => Enumerable.Range(0, frame.U16(11))
        .Select(i => (frame.I32(13 + i * 6), (int)(sbyte)frame.U8(18 + i * 6)));

    private static int Strength(Player player) => Total(player).U16(13);
    private static int Vitality(Player player) => Total(player).U16(15);
    private static byte[] Total(Player player) => player.Everything(1000).Last(f => f.U32(7) == player.Handle && f.U8(95) == 0);
}
