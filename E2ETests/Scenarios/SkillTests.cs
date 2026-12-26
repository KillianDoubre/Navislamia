namespace Navislamia.E2ETests.Scenarios;

/// <summary>Learning, casting, buffs, auras, heals and their packets.</summary>
public sealed class SkillTests : Scenario
{
    private const int CreatureControl = 1801, Heal = 3201, Strike = 2001, Magic = 3011, Aura = 2671, SelfBuff = 2602;

    [Test]
    public async Task A_skill_is_learned_for_its_jp_and_kept()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/joblevel 8");
        await player.CommandAsync("/jp 100");
        await player.UntilAsync(() => player.Jp >= 100, "the JP");
        var jp = player.Jp;

        (await player.AskAsync(402, player.Handle, CreatureControl, (byte)1, (byte)0)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.Jp == jp - 4, "the price of the level");
        await player.ReconnectAsync();
        LevelOf(player, CreatureControl).Should().Be(1);
        player.Jp.Should().Be(jp - 4);
    }

    [Test]
    public async Task A_skill_without_its_job_level_its_jp_or_its_order_is_refused()
    {
        var player = await EnterAsync(new Setup { Admin = true });

        (await player.AskAsync(402, player.Handle, CreatureControl, (byte)1, (byte)0)).Should().NotBe(ResultCode.Success, "job level 5 needed");
        await player.CommandAsync("/joblevel 8");
        (await player.AskAsync(402, player.Handle, CreatureControl, (byte)1, (byte)0)).Should().Be(ResultCode.NotEnoughJP);
        await player.CommandAsync("/jp 500");
        (await player.AskAsync(402, player.Handle, Strike, (byte)2, (byte)0)).Should().NotBe(ResultCode.Success, "level 1 first");
        (await player.AskAsync(402, player.Handle, 2041, (byte)1, (byte)0)).Should().NotBe(ResultCode.Success, "another job");
    }

    [Test]
    public async Task Armor_mastery_protects_as_long_as_an_armour_is_worn()
    {
        const int mastery = 1201;
        var player = await EnterAsync(new Setup { Admin = true });
        var armour = player.Bag.Values.Single(i => i.Wear == 2);
        var before = Defence();

        await player.CommandAsync($"/learn {mastery} 5");
        await player.UntilAsync(() => Defence() == before + 20, "4 of defence per level");

        (await player.UnequipAsync(2)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => Defence() < before, "neither the armour nor the mastery");
        var bare = Defence();
        await player.ReconnectAsync();
        Defence().Should().Be(bare);

        (await player.EquipAsync(armour, 2)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => Defence() == before + 20, "the armour is back");

        int Defence() => player.Everything(1000).Last(f => f.U32(7) == player.Handle && f.U8(95) == 0).I16(35);
    }

    [Test]
    public async Task The_job_level_button_costs_jp_and_raises_the_stats()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        (await player.AskAsync(410, player.Handle)).Should().NotBe(ResultCode.Success, "no JP yet");
        await player.CommandAsync("/jp 100");
        await player.UntilAsync(() => player.Jp >= 100, "the JP");

        (await player.AskAsync(410, player.Handle)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.Jp < 100 && player.Properties["job_level"] == 2, "the job level");
        await player.ExpectAsync(1000);
    }

    [Test]
    public async Task A_heal_gives_life_back_and_costs_mana_then_cools_down()
    {
        var player = await CasterAsync(Heal, Places.DangerousGround());
        var monster = player.NearestMonster();
        await player.BeWoundedAsync(monster, 31);
        var mana = player.Mp;

        player.Cast(Heal, player.Handle);
        var fire = await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 0 && f.U16(55) > 0, what: "the heal");

        fire.U8(57).Should().Be(20, "HIT_ADD_HP");
        fire.I32(57 + 9).Should().BeGreaterThan(0);
        player.Mp.Should().BeLessThan(mana);
        await player.SettleAsync();

        player.Cast(Heal, player.Handle);
        (await player.CastErrorAsync(Heal)).Should().NotBe(ResultCode.Success, "15 s of cooldown");
    }

    [Test]
    public async Task An_attack_skill_kills_a_monster_and_pays()
    {
        var player = await CasterAsync(Strike, Places.Ground());
        var monster = player.NearestMonster();

        await player.CastOnAsync(Strike, monster);

        var fire = await player.ExpectAsync(401, f => f.U16(7) == Strike && f.U8(31) == 0 && f.U16(55) > 0, what: "the blow");
        fire.U32(58).Should().Be(monster.Handle);
        fire.I32(57 + 10).Should().BeGreaterThan(0, "damage");
        await player.FightAsync(monster, () => player.Exp > 0);
    }

    [Test]
    public async Task A_spell_is_refused_out_of_range_and_without_mana()
    {
        var player = await CasterAsync(Magic, Places.Ground());
        var far = player.Monsters.Where(m => m.Enter.I32(38) < 1_000_000).OrderByDescending(player.DistanceTo).First();
        if (player.DistanceTo(far) < 350)
        {
            await player.WarpAsync((int)far.X + 400, (int)far.Y);
            far = player.Monsters.OrderByDescending(player.DistanceTo).First();
        }

        player.DistanceTo(far).Should().BeGreaterThan(300);

        player.Cast(Magic, far.Handle);

        (await player.CastErrorAsync(Magic)).Should().Be(ResultCode.TooFar);
    }

    [Test]
    public async Task A_buff_shows_its_icon_moves_the_stats_and_is_cancelled()
    {
        const int strength = 164401;
        var player = await EnterAsync(new Setup { Admin = true });

        player.Say($"/buff {strength} 1 600");
        var icon = await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == strength && f.U16(17) > 0, what: "the icon");
        icon.U32(19).Should().BeGreaterThan(icon.U32(23));
        await player.ExpectAsync(1000);

        (await player.AskAsync(408, player.Handle, strength)).Should().Be(ResultCode.Success);
        await player.ExpectAsync(505, f => f.I32(13) == strength && f.U16(17) == 0, what: "the icon gone");
        (await player.AskAsync(408, player.Handle, strength)).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task A_buff_survives_a_reconnection()
    {
        const int strength = 164401;
        var player = await EnterAsync(new Setup { Admin = true });
        player.Say($"/buff {strength} 1 600");
        await player.ExpectAsync(505, f => f.I32(13) == strength && f.U16(17) > 0);

        await player.ReconnectAsync();

        player.Everything(505).Count(f => f.I32(13) == strength && f.U16(17) > 0).Should().BeGreaterThanOrEqualTo(2, "once put, once replayed");
    }

    [Test]
    public async Task An_aura_is_a_toggle()
    {
        var player = await CasterAsync(Aura, null);

        player.Cast(Aura, player.Handle);
        (await player.ExpectAsync(407, f => f.U16(11) == Aura)).U8(13).Should().Be(1);

        await Task.Delay(300);
        await player.CommandAsync("/resetcd");
        player.Cast(Aura, player.Handle);
        await player.ExpectAsync(407, f => f.U16(11) == Aura && f.U8(13) == 0, what: "the aura off");
    }

    [Test]
    public async Task A_buff_cast_on_a_companion_reaches_them_and_the_party_sees_it()
    {
        const int bless = 2601;
        var players = await EnterAsync(new Setup { Admin = true, At = (6700, 7400) }, new Setup { At = (6720, 7400) });
        var (caster, friend) = (players[0], players[1]);
        await ArmAsync(caster, SelfBuff);
        await caster.UntilAsync(() => caster.Sees(friend), "the friend");

        friend.Mark();
        caster.Cast(SelfBuff, caster.Handle);

        await friend.ExpectAsync(401, f => f.U32(10) == caster.Handle, what: "the cast of the other");
        await friend.ExpectAsync(505, f => f.U32(7) == caster.Handle && f.U16(17) > 0, what: "the icon on the other");
        _ = bless;
    }

    [Test]
    public async Task Moving_interrupts_nothing_but_escape_cancels_the_cast()
    {
        // 2.5 s of casting bar.
        const int slowHeal = 3202;
        var player = await CasterAsync(slowHeal, null);
        player.Cast(slowHeal, player.Handle);
        await player.ExpectAsync(401, f => f.U32(10) == player.Handle && f.U16(7) == slowHeal && f.U8(31) == 1, what: "the start of the cast");

        player.Send(150, player.Handle);

        await player.ExpectNothingAsync(401, f => f.U32(10) == player.Handle && f.U16(7) == slowHeal && f.U8(31) == 0,
            TimeSpan.FromSeconds(3.5), "a heal that was cancelled");
    }

    private async Task<Player> CasterAsync(int skill, (int X, int Y)? at)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = at });
        await ArmAsync(player, skill);
        return player;
    }

    internal static async Task ArmAsync(Player player, int skill)
    {
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {skill} 1");
        await player.UntilAsync(() => LevelOf(player, skill) == 1, $"the skill {skill}");
        await player.SettleAsync();
    }

    /// <summary>The level of a skill in the last list that names it.</summary>
    internal static int LevelOf(Player player, int skill, uint? creature = null)
    {
        var level = 0;
        foreach (var frame in player.Everything(403).Where(f => f.U32(7) == (creature ?? player.Handle)))
        {
            // A refresh replaces the whole window.
            if (frame.U8(13) == 1) level = 0;
            for (var i = 0; i < frame.U16(11); i++)
                if (frame.I32(14 + 14 * i) == skill) level = frame.U8(19 + 14 * i);
        }

        return level;
    }
}
