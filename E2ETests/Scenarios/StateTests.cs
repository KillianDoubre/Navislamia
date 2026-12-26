namespace Navislamia.E2ETests.Scenarios;

/// <summary>The states that end, spread, hide or cost by themselves, as the client is told of them.</summary>
public sealed class StateTests : Scenario
{
    private const int Sleep = 6005, Hide = 6016, Instant = 13461, Congestion = 163420, Emanation = 13492, Spread = 23492;
    private const int Heal = 3201;

    private static bool On(byte[] frame, uint unit, int state) => frame.U32(7) == unit && frame.I32(13) == state && frame.U16(17) > 0;
    private static bool Off(byte[] frame, uint unit, int state) => frame.U32(7) == unit && frame.I32(13) == state && frame.U16(17) == 0;

    private async Task<Player> CasterAsync((int X, int Y)? at)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = at });
        await SkillTests.ArmAsync(player, Heal);
        return player;
    }

    private static async Task BearAsync(Player player, int state, int level = 1, int seconds = 60)
    {
        player.Mark();
        player.Say($"/buff {state} {level} {seconds}");
        await player.ExpectAsync(505, f => On(f, player.Handle, state), what: $"the state {state}");
    }

    [Test]
    public async Task A_blow_wakes_a_sleeper()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.DangerousGround() });
        await player.CommandAsync("/level 20");
        var monster = player.NearestMonster();
        await player.BeWoundedAsync(monster);

        // Longer than the wait below: it is a blow that ends it, not the time.
        await BearAsync(player, Sleep, seconds: 120);

        // Only a blow that lands wakes: the monster may miss a few times first, and a neighbour may be the one that lands it.
        await player.ExpectAsync(505, f => Off(f, player.Handle, Sleep), TimeSpan.FromSeconds(60), "the waking");
        player.Received(101).Should().Contain(f => f.U32(7) != player.Handle && f.U32(11) == player.Handle);
    }

    /// <summary>A fighter an angry monster is on, who cannot die and does not kill it.</summary>
    private async Task<(Player Player, Seen Monster)> StandoffAsync(params int[] skills)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        await player.CommandAsync("/level 120");
        await player.CommandAsync("/immortal");
        foreach (var skill in skills) await player.CommandAsync($"/learn {skill} 1");
        await player.CommandAsync("/heal");
        var (x, y) = Places.ToughGround();
        await player.WarpAsync(x, y);
        var monster = player.NearestMonster();
        await player.FightAsync(monster, () => player.Received(101).Any(f => f.U32(7) == monster.Handle && f.U32(11) == player.Handle));
        await player.AttackAsync(0);
        return (player, monster);
    }

    /// <summary>Casts until the state lands on the monster, which may resist it (<c>CastRules.StateLandingChance</c>).</summary>
    private static async Task PutAsync(Player player, Seen monster, int skill, int state)
    {
        for (var tries = 1; ; tries++)
        {
            await player.CastOnAsync(skill, monster);
            await player.ExpectAsync(401, f => f.U16(7) == skill && f.U32(10) == player.Handle && f.U8(31) == 5, what: $"the end of the cast of {skill}");
            await Task.Delay(300);
            if (tries == 10 || player.Received(505).Any(f => On(f, monster.Handle, state))) break;
            await player.CommandAsync("/resetcd");
            await player.CommandAsync("/heal");
        }

        await player.ExpectAsync(505, f => On(f, monster.Handle, state), what: $"the state {state} of the monster");
        // What was already on its way.
        await Task.Delay(700);
        player.Mark();
    }

    private static bool Strikes(byte[] frame, uint attacker) => frame.U32(7) == attacker && frame.U8(21) > 0;

    [Test]
    public async Task A_stunned_monster_neither_strikes_nor_walks_until_it_comes_round()
    {
        const int blow = 63010, stun = 6006;
        var (player, monster) = await StandoffAsync(blow);

        await PutAsync(player, monster, blow, stun);

        await player.ExpectNothingAsync(101, f => Strikes(f, monster.Handle), TimeSpan.FromSeconds(3));
        player.Received(8).Should().NotContain(f => f.U32(11) == monster.Handle);
        await player.ExpectAsync(505, f => Off(f, monster.Handle, stun), what: "the end of the stun");
        await player.ExpectSwingAsync(monster.Handle, player.Handle, TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task A_rooted_monster_does_not_follow_until_it_is_free()
    {
        const int snare = 3023, root = 13023;
        var (player, monster) = await StandoffAsync(snare);

        await PutAsync(player, monster, snare, root);
        player.Send(LoadTest.Frames.MoveRequestFrame(player.Handle, player.X, player.Y, Player.Tick(), player.X + 130, player.Y));
        await player.ExpectNothingAsync(8, f => f.U32(11) == monster.Handle, TimeSpan.FromSeconds(3), "a step of the monster");
        await player.ExpectAsync(505, f => Off(f, monster.Handle, root), what: "the end of the root");
        // It comes nearer, or strikes from where it stands when its reach is long enough.
        await player.UntilAsync(() => player.Received(8).Any(f => f.U32(11) == monster.Handle && f.U16(17) > 0)
            || player.Received(101).Any(f => Strikes(f, monster.Handle)), "the fight to go on");
    }

    [Test]
    public async Task A_frightened_monster_runs_away_and_does_not_strike()
    {
        const int howl = 41506, fear = 6008;
        var (player, monster) = await StandoffAsync(howl);

        await PutAsync(player, monster, howl, fear);

        await player.ExpectAsync(8, f => f.U32(11) == monster.Handle && f.U16(17) > 0, what: "the flight");
        player.Received(101).Should().NotContain(f => Strikes(f, monster.Handle));
    }

    [Test]
    public async Task A_stunned_player_stops_striking_then_goes_on()
    {
        const int stun = 6006;
        var (player, monster) = await StandoffAsync();
        await player.FightAsync(monster);

        await BearAsync(player, stun, seconds: 5);
        await Task.Delay(300);
        player.Mark();

        await player.ExpectNothingAsync(101, f => Strikes(f, player.Handle), TimeSpan.FromSeconds(3));
        // The attack was only held: it goes on by itself.
        await player.ExpectAsync(101, f => Strikes(f, player.Handle), TimeSpan.FromSeconds(12), "the next swing");
    }

    [Test]
    public async Task A_frightened_player_runs_and_its_own_steps_are_refused()
    {
        const int fear = 6008;
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        var (x, y) = (player.X, player.Y);
        await player.SettleAsync();

        await BearAsync(player, fear, seconds: 4);

        var run = await player.ExpectAsync(8, f => f.U32(11) == player.Handle && f.U16(17) > 0, what: "the flight");
        MathF.Sqrt(MathF.Pow(run.F32(19) - x, 2) + MathF.Pow(run.F32(23) - y, 2)).Should().BeApproximately(120, 2);
        player.Send(LoadTest.Frames.MoveRequestFrame(player.Handle, x, y, Player.Tick(), x, y));
        await player.ExpectAsync(0, f => f.U16(7) == 5 && f.U16(9) == (ushort)ResultCode.NotActable, what: "the refusal of its own step");
        await player.ExpectAsync(505, f => Off(f, player.Handle, fear), what: "the end of the fear");
    }

    [Test]
    public async Task A_hidden_player_loses_its_attacker_until_it_casts()
    {
        var player = await CasterAsync(Places.DangerousGround());
        var monster = player.NearestMonster();
        await player.FightAsync(monster, () => player.Received(101).Any(f => f.U32(7) == monster.Handle && f.U32(11) == player.Handle));
        await player.AttackAsync(0);

        // A blow already on its way still finds it, and shows it.
        for (var tries = 0; tries < 5; tries++)
        {
            await BearAsync(player, Hide);
            await Task.Delay(700);
            if (!player.Received(505).Any(f => Off(f, player.Handle, Hide))) break;
        }

        player.Mark();
        await player.ExpectNothingAsync(101, f => f.U32(7) == monster.Handle, during: TimeSpan.FromSeconds(3), what: "a blow on a hidden player");
        player.Received(505).Should().NotContain(f => Off(f, player.Handle, Hide));

        player.Cast(Heal, player.Handle);
        await player.ExpectAsync(505, f => Off(f, player.Handle, Hide), what: "the end of the hiding");
    }

    [Test]
    public async Task A_state_makes_the_spells_instant()
    {
        var player = await CasterAsync(null);
        player.Cast(Heal, player.Handle);
        var slow = await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 1, what: "the cast");
        await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 5, what: "the end of the cast");
        slow.U32(48).Should().BeGreaterThan(0);
        await player.CommandAsync("/resetcd");

        await BearAsync(player, Instant);
        player.Mark();
        player.Cast(Heal, player.Handle);

        (await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 1, what: "the cast")).U32(48).Should().Be(0);
        await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 0, what: "the spell");
    }

    [Test]
    public async Task The_lightning_congestion_takes_hp_and_mp_every_second()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/level 60");
        await player.SettleAsync();
        await BearAsync(player, Congestion);

        await player.ExpectAsync(406, f => f.U32(7) == player.Handle, what: "the first second");
        await player.UntilAsync(() => player.Hp <= player.Properties["max_hp"] - 44 && player.Mp <= player.Properties["max_mp"] - 44,
            "two seconds of it");
    }

    [Test]
    public async Task A_state_puts_another_one_on_the_enemies_around_its_bearer()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.ToughGround(), Character = c => c.Lv = 60 });
        await player.CommandAsync("/immortal");
        var monster = player.NearestMonster();
        await player.FightAsync(monster);

        await BearAsync(player, Emanation, 5);

        await player.ExpectAsync(505, f => On(f, monster.Handle, Spread), what: "the state of the monster");
    }
}
