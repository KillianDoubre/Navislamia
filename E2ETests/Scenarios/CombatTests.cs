namespace Navislamia.E2ETests.Scenarios;

public sealed class CombatTests : Scenario
{
    [Test]
    public async Task A_monster_is_fought_to_death_for_experience_and_disappears()
    {
        var player = await HunterAsync(level: 12);
        var exp = player.Exp;
        var monster = player.NearestMonster();


        await player.FightAsync(monster);

        var (damage, left) = await player.ExpectSwingAsync(player.Handle, monster.Handle);
        left.Should().BeLessThanOrEqualTo(monster.Enter.I32(38));
        await player.FightAsync(monster, () => player.Received(500).Any(f => f.U32(7) == monster.Handle && (f.U32(11) & (1 << 8)) != 0));
        await player.UntilAsync(() => player.Exp > exp, "the experience");
        await player.UntilAsync(() => !player.World.ContainsKey(monster.Handle), "the corpse to go", TimeSpan.FromSeconds(9));
    }

    [Test]
    public async Task A_monster_that_is_hit_strikes_back()
    {
        var player = await EnterAsync(new Setup { At = Places.DangerousGround() });
        var monster = player.NearestMonster();
        var hp = player.Hp;

        await player.FightAsync(monster);

        await player.ExpectSwingAsync(monster.Handle, player.Handle, TimeSpan.FromSeconds(12));
        await player.UntilAsync(() => player.Hp < hp, "a wound", TimeSpan.FromSeconds(12));
    }

    [Test]
    public async Task A_struck_monster_calls_the_others_of_its_group()
    {
        var (ground, groups) = Places.KinGround();
        var player = await EnterAsync(new Setup { Admin = true, At = ground, Character = c => c.Lv = 50 });
        await player.CommandAsync("/immortal on");
        int GroupOf(Seen o) => o.Kind == Seen.MonsterKind ? groups.GetValueOrDefault(Player.ResourceOf(o), -1) : -1;
        // The closest pair: the call carries four fifths of their sight.
        var pack = player.World.Values.Where(o => GroupOf(o) >= 0).ToArray();
        var (struck, kin) = pack.SelectMany(a => pack.Where(b => b.Handle != a.Handle && GroupOf(b) == GroupOf(a)).Select(b => (a, b)))
            .MinBy(p => Math.Abs(p.a.X - p.b.X) + Math.Abs(p.a.Y - p.b.Y));
        TestContext.WriteLine($"{Player.ResourceOf(struck)} at {struck.X},{struck.Y}, {Player.ResourceOf(kin)} at {kin.X},{kin.Y}");

        await player.FightAsync(struck);

        try
        {
            // Any of them: none strikes first, so whoever does was called, and the nearest may be held back by the crowd.
            var others = pack.Where(o => o.Handle != struck.Handle && GroupOf(o) == GroupOf(struck)).Select(o => o.Handle).ToHashSet();
            await player.ExpectAsync(101, f => others.Contains(f.U32(7)) && f.U32(11) == player.Handle,
                TimeSpan.FromSeconds(20), "a blow of the others");
        }
        catch (AssertionException)
        {
            var seen = new ushort[] { 3, 8, 9, 101, 401, 500, 505 }.SelectMany(player.Everything).Where(f => f.Length >= 15 && (f.U32(7) == kin.Handle || f.U32(8) == kin.Handle || f.U32(11) == kin.Handle));
            TestContext.WriteLine($"{kin.Handle}: {string.Join(Environment.NewLine, seen.Select(f => $"{f.Id()} {Convert.ToHexString(f.AsSpan(7))}"))}");
            throw;
        }
    }

    [Test]
    public async Task Escape_stops_the_attack()
    {
        var player = await HunterAsync();
        var monster = player.NearestMonster();

        await player.FightAsync(monster);
        await player.ExpectSwingAsync(player.Handle, monster.Handle);

        player.Send(511, 0u);
        player.Send(150, player.Handle);
        await Task.Delay(300);
        player.Mark();

        await player.ExpectNothingAsync(101, f => f.U32(7) == player.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(2.5));
    }

    [Test]
    public async Task A_dead_player_loses_experience_and_comes_back_in_town()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        await player.CommandAsync("/level 20");
        await player.UntilAsync(() => player.Level == 20, "the level");
        var exp = player.Exp;
        var (x, y) = (player.X, player.Y);

        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");
        (await player.AskAsync(513, player.Handle, (sbyte)0)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.Hp > 0, "being alive again");
        (player.X, player.Y).Should().NotBe((x, y));
        player.Level.Should().Be(20);
        player.Exp.Should().BeLessThanOrEqualTo(exp);
    }

    [Test]
    public async Task A_living_player_cannot_resurrect_and_a_dead_one_cannot_act()
    {
        var player = await HunterAsync();
        (await player.AskAsync(513, player.Handle, (sbyte)0)).Should().NotBe(ResultCode.Success);
        var monster = player.NearestMonster();

        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");
        await player.AttackAsync(monster.Handle);

        await player.ExpectNothingAsync(101, f => f.U32(7) == player.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task A_death_takes_the_blessings_and_only_a_potion_gives_them_back()
    {
        const int strength = 164401;
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground(), Items = new[] { (910004, 1L) } });
        async Task DieAsync()
        {
            player.Say($"/buff {strength} 1 600");
            await player.ExpectAsync(505, f => f.I32(13) == strength && f.U16(17) > 0, what: "the blessing");
            player.Say("/die");
            await player.ExpectAsync(505, f => f.I32(13) == strength && f.U16(17) == 0, what: "the end of the blessing");
        }

        await DieAsync();
        (await player.AskAsync(513, player.Handle, (sbyte)2)).Should().Be(ResultCode.Success);
        player.Received(505).Should().Contain(f => f.I32(13) == strength && f.U16(17) == 1, "the potion gives it back");

        await DieAsync();
        (await player.AskAsync(513, player.Handle, (sbyte)0)).Should().Be(ResultCode.Success);
        player.Received(505).Should().NotContain(f => f.I32(13) == strength && f.U16(17) > 0);
    }

    [Test]
    public async Task A_resurrection_potion_raises_the_player_in_place()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground(), Items = new[] { (910004, 2L) } });
        var (x, y) = (player.X, player.Y);
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");

        (await player.AskAsync(513, player.Handle, (sbyte)2)).Should().Be(ResultCode.Success);

        await player.UntilAsync(() => player.Hp > 0 && player.CountOf(910004) == 1, "being alive for one potion");
        (player.X, player.Y).Should().Be((x, y));
    }

    [Test]
    public async Task A_level_up_fills_the_life_and_raises_the_maximum()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        var before = player.Properties["max_hp"];

        await player.CommandAsync("/level 10");

        await player.UntilAsync(() => player.Level == 10 && player.Properties["max_hp"] > before, "the level up");
        await player.UntilAsync(() => player.Hp == player.Properties["max_hp"], "full life");
    }

    [Test]
    public async Task A_dead_monster_comes_back_for_its_killer_and_for_who_stands_near()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground });
        var (hunter, watcher) = (players[0], players[1]);
        var alive = watcher.Monsters.Count();
        await hunter.SlayAsync(hunter.NearestMonster());
        foreach (var player in players)
            await player.UntilAsync(() => player.Monsters.Count() < alive, "the corpses to go", TimeSpan.FromSeconds(9));

        // The watcher does not move: nothing it does asks for the monsters around it.
        foreach (var player in players)
            await player.UntilAsync(() => player.Monsters.Count() >= alive, "the respawn", TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task The_same_monster_killed_by_two_strangers_pays_both()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { Admin = true, At = ground });
        var (one, two) = (players[0], players[1]);
        await two.CommandAsync("/immortal");
        var monster = one.NearestMonster();
        // Handles are per client: the same monster is the one standing at the same place.
        var same = two.Monsters.OrderBy(m => Math.Abs(m.X - monster.X) + Math.Abs(m.Y - monster.Y)).First();
        // Everything and not Received: a first blow can kill, and the second fight sets a new mark.
        bool Dead() => one.Everything(500).Any(f => f.U32(7) == monster.Handle && (f.U32(11) & (1 << 8)) != 0);
        await Task.WhenAll(one.FightAsync(monster), two.FightAsync(same));
        await Task.WhenAll(one.FightAsync(monster, Dead, TimeSpan.FromSeconds(40)), two.FightAsync(same, Dead, TimeSpan.FromSeconds(40)));

        await one.UntilAsync(() => one.Exp > 0, "its share");
        await two.UntilAsync(() => two.Exp > 0, "its share");
    }

    private async Task<Player> HunterAsync(int level = 0)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        if (level > 0)
        {
            await player.CommandAsync($"/level {level}");
            await player.UntilAsync(() => player.Level == level, "the level");
        }

        return player;
    }
}
