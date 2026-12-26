using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Skill cards bound to a skill (284, 285, 286), what they change, and the items born enhanced or dropped worn.</summary>
public sealed class SkillCardTests : Scenario
{
    private const int Heal = 3201, Strike = 2001, StrongHeal = 5032015, WeakHeal = 503201, StrikeCard = 502001;
    private const int Revival = 13472, Aura = 2671, Blade = 2010807, Sword = 103101, CreatureCard = 540071;

    [Test]
    public async Task A_bound_card_strengthens_its_skill_until_it_is_freed()
    {
        var player = await HealerAsync();
        await GiveAsync(player, StrongHeal, 1);
        var plain = await HealWhenHurtAsync(player);

        await BindAsync(player, player.Item(StrongHeal).Handle);
        var strong = await HealWhenHurtAsync(player);
        strong.Should().BeGreaterThanOrEqualTo(plain + 200, "+5 is worth 5 × 40, and a share of the maximum");

        await FreeAsync(player, player.Item(StrongHeal).Handle);
        (await HealWhenHurtAsync(player)).Should().Be(plain);
    }

    [Test]
    public async Task A_skill_takes_one_card_and_only_when_it_is_learned()
    {
        var player = await HealerAsync();
        await GiveAsync(player, StrongHeal, 1);
        await GiveAsync(player, WeakHeal, 1);
        await GiveAsync(player, StrikeCard, 1);
        var card = player.Item(StrongHeal).Handle;

        await BindAsync(player, card);

        (await player.AskAsync(284, player.Item(WeakHeal).Handle, player.Handle)).Should().Be(ResultCode.AccessDenied, "the skill has its card");
        (await player.AskAsync(284, player.Item(StrikeCard).Handle, player.Handle)).Should().Be(ResultCode.AccessDenied, "not learned");
        (await player.AskAsync(284, card, player.Handle)).Should().Be(ResultCode.AccessDenied, "already bound");
        (await player.AskAsync(285, player.Item(WeakHeal).Handle, player.Handle)).Should().Be(ResultCode.AccessDenied, "not bound");

        await player.ReconnectAsync();
        await player.ExpectAsync(286, f => f.U32(7) == card && f.U32(11) == player.Handle, what: "the bound card at world entry");
        await FreeAsync(player, card);
        await BindAsync(player, player.Item(WeakHeal).Handle);
    }

    [Test]
    public async Task A_bound_card_leaves_the_bag_by_no_way_and_a_burst_does_not_keep_its_strength()
    {
        var player = await HealerAsync();
        await GiveAsync(player, StrongHeal, 1);
        var plain = await HealWhenHurtAsync(player);
        var card = player.Item(StrongHeal).Handle;
        await BindAsync(player, card);

        player.Send(203, card, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(0, "a bound card does not fall");
        await player.AskAsync(208, (byte)1, card, 1L);
        player.CountOf(StrongHeal).Should().Be(1);

        var bind = Wire.Frame(284, card, player.Handle);
        var free = Wire.Frame(285, card, player.Handle);
        await CheatEconomyTests.BurstAsync(player, Enumerable.Range(0, 11).Select(i => i % 2 == 0 ? free : bind));

        player.Send(203, card, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(1, "the last request freed it");
        (await HealWhenHurtAsync(player)).Should().Be(plain, "a card on the ground strengthens nothing");
    }

    [Test]
    public async Task An_aura_takes_mana_as_long_as_it_is_lit()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {Aura} 1");
        await player.SettleAsync();

        player.Cast(Aura, player.Handle);
        await player.ExpectAsync(407, f => f.U16(11) == Aura && f.U8(13) == 1, what: "the aura");

        await player.UntilAsync(() => new[] { 12673, 6508 }.All(state => player.Received(505).Any(f => f.I32(13) == state && f.U16(17) > 0)), "its two states");
        await player.UntilAsync(() => Payments(player).Count() >= 2, "a payment every five seconds", TimeSpan.FromSeconds(8));
        Payments(player).Should().AllSatisfy(paid => paid.Should().Be(13, "11 + 2 a level"));

        await player.CommandAsync("/resetcd");
        player.Mark();
        player.Cast(Aura, player.Handle);
        await player.ExpectAsync(407, f => f.U16(11) == Aura && f.U8(13) == 0, what: "the aura put out");
        await player.ExpectAsync(505, f => f.I32(13) == 6508 && f.U16(17) == 0, what: "its second state gone");
    }

    /// <summary>What the player paid after its cast. The regeneration comes in between, in its own frame.</summary>
    private static List<long> Payments(Player player)
    {
        long? mana = null;
        var paid = new List<long>();
        foreach (var frame in player.Received())
        {
            if (frame.Id() == 516 && frame.U32(7) == player.Handle) mana = mana is null ? null : frame.I32(23);
            if (frame.Id() != 507 || frame.U32(7) != player.Handle || frame.Ascii(12, 16).TrimEnd('\0') != "mp") continue;
            if (mana is { } before) paid.Add(before - frame.I64(28));
            mana = frame.I64(28);
        }

        return paid;
    }

    [Test]
    public async Task An_item_starts_at_the_level_and_enhancement_of_its_resource()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await GiveAsync(player, Blade, 1);
        await GiveAsync(player, StrongHeal, 1);
        await GiveAsync(player, WeakHeal, 1);
        await GiveAsync(player, CreatureCard, 1);

        player.Item(Blade).Enhance.Should().Be(10);
        await player.CommandAsync($"/item {Blade} 3");
        await player.SettleAsync();
        player.ItemsOf(Blade).Select(blade => blade.Count).Should().Equal(new[] { 1L, 1L }, "a blade does not pile up");
        player.Item(StrongHeal).Enhance.Should().Be(5);
        player.Item(WeakHeal).Enhance.Should().Be(1, "a skill card starts at 1");
        (player.Item(CreatureCard).Flag & 0x8000_0000).Should().NotBe(0, "it comes with its creature");
    }

    [Test]
    public async Task A_creature_card_that_comes_with_its_creature_is_formed()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/learn 1801 1");
        await GiveAsync(player, CreatureCard, 1);

        await CreatureTests.FormAsync(player, player.Item(CreatureCard));

        await player.ExpectAsync(301, f => f.U32(7) == player.Item(CreatureCard).Handle, what: "the creature of the card");
    }

    [Test]
    public async Task A_worn_out_piece_dropped_and_taken_back_is_neither_repaired_nor_changed()
    {
        var player = await EnterAsync(new Setup
        {
            At = (173000, 52300), Items = new[] { (Sword, 1L) },
            Character = c =>
            {
                var blade = c.Items.Single(i => i.ItemResourceId == Sword);
                (blade.Level, blade.Enhance, blade.EtherealDurability, blade.Endurance) = (10, 17, 1_234, 7);
            }
        });

        player.Send(203, player.Item(Sword).Handle, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(1);
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Sword), "the sword on the ground");
        (await player.TakeAsync(player.World.Values.First(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Sword))).Should().Be(ResultCode.Success);

        await using var db = GameWorld.Telecaster();
        var back = db.Items.Single(i => i.CharacterId == player.Id && i.ItemResourceId == Sword);
        (back.Level, back.Enhance, back.EtherealDurability, back.Endurance).Should().Be((10u, 17u, 1_234, 7));
    }

    private async Task<Player> HealerAsync()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (173000, 52300) });
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {Heal} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Heal) == 1, "the heal");
        return player;
    }

    private static async Task GiveAsync(Player player, int code, long count)
    {
        var before = player.CountOf(code);
        await player.CommandAsync($"/item {code} {count}");
        await player.UntilAsync(() => player.CountOf(code) == before + count, $"the item {code}");
    }

    private static async Task BindAsync(Player player, uint card)
    {
        player.Send(284, card, player.Handle);
        await player.ExpectAsync(286, f => f.U32(7) == card && f.U32(11) == player.Handle, what: "the card bound");
    }

    private static async Task FreeAsync(Player player, uint card)
    {
        player.Send(285, card, player.Handle);
        await player.ExpectAsync(286, f => f.U32(7) == card && f.U32(11) == 0, what: "the card freed");
    }

    /// <summary>Dies with a revival state, stands up with part of its life, heals: what the heal is worth.</summary>
    private static async Task<int> HealWhenHurtAsync(Player player)
    {
        await player.CommandAsync($"/buff {Revival}");
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "its death");
        (await player.AskAsync(513, player.Handle, (sbyte)1)).Should().Be(ResultCode.Success);
        await player.CommandAsync("/resetcd");
        await player.SettleAsync();
        player.Mark();
        player.Cast(Heal, player.Handle);
        var fire = await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U32(10) == player.Handle && f.U8(31) == 0 && f.U16(55) > 0, what: "the heal");
        await player.SettleAsync();
        return fire.I32(57 + 9);
    }
}
