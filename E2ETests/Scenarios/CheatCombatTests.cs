using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// What the client greys out or paces by itself, asked all the same by a modified one: a spell without its weapon, its
/// arrows, its life or its pause, on the walk, or on somebody else's behalf.
/// </summary>
public sealed class CheatCombatTests : Scenario
{
    private const int Arrow = 100001, Bow = 108101, BowShot = 2303, Blood = 47016, Strike = 2001;

    [Test]
    public async Task A_bow_shot_needs_the_bow_and_spends_an_arrow()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground(), Items = new[] { (Bow, 1L), (Arrow, 5L) } });
        await ArmAsync(player, BowShot);
        var monster = player.NearestMonster();

        (await AttemptAsync(player, BowShot, monster)).Should().Be(ResultCode.LimitWeapon);
        (await player.EquipAsync(player.Item(Bow), 0)).Should().Be(ResultCode.Success);
        (await AttemptAsync(player, BowShot, monster)).Should().Be(ResultCode.NotEnoughBullet);
        (await player.EquipAsync(player.Item(Arrow), 1)).Should().Be(ResultCode.Success);
        await player.SettleAsync();

        await player.CastOnAsync(BowShot, monster);

        await player.ExpectAsync(401, f => f.U16(7) == BowShot && f.U8(31) == 0, what: "the shot");
        await player.UntilAsync(() => player.CountOf(Arrow) == 4, "an arrow less");
    }

    [Test]
    public async Task Spells_are_not_chained_and_cost_their_life()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        await ArmAsync(player, Blood);
        await player.CommandAsync("/heal");
        var monster = player.NearestMonster();
        var life = player.Hp;

        await player.CastOnAsync(Blood, monster, times: 10);
        await player.ExpectAsync(401, f => f.U16(7) == Blood && f.U8(31) == 0, what: "the first blow");
        await player.SettleAsync();

        player.Received(401).Count(f => f.U16(7) == Blood && f.U8(31) == 0).Should().Be(1);
        player.Hp.Should().BeLessThanOrEqualTo(life - 100, "130 of life, less what comes back meanwhile");
    }

    [Test]
    public async Task A_caster_stands_still()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.DevaTown }, new Setup { At = Places.DevaTown });
        var (caster, witness) = (players[0], players[1]);
        await ArmAsync(caster, 3201);
        await caster.UntilAsync(() => caster.Sees(witness), "the witness");
        var (x, y) = (caster.X, caster.Y);
        Player.MarkAll(players);

        caster.Send(Frames.MoveRequestFrame(caster.Handle, x, y, Player.Tick(), x + 300, y));
        await witness.ExpectAsync(8, f => f.U32(11) == caster.Handle, what: "the walk");
        witness.Mark();
        caster.Cast(3201, caster.Handle);

        var stop = await witness.ExpectAsync(8, f => f.U32(11) == caster.Handle, what: "the stop");
        (stop.U16(17) == 0 || Math.Abs(stop.F32(19) - x) < 60).Should().BeTrue("it goes nowhere");
    }

    [Test]
    public async Task Nobody_casts_with_the_hands_of_another()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.Ground() }, new Setup { Admin = true, At = Places.DevaTown });
        var (cheater, other) = (players[0], players[1]);
        await ArmAsync(other, 3201);
        Player.MarkAll(players);

        cheater.Send(400, (ushort)3201, other.Handle, other.Handle, cheater.X, cheater.Y, 0f, (byte)0, (byte)1);

        await other.ExpectNothingAsync(401, f => f.U32(10) == other.Handle, during: TimeSpan.FromSeconds(1));
        cheater.Received(401).Should().NotContain(f => f.U8(31) == 0);
    }

    [Test]
    public async Task An_unlearned_or_overrated_skill_does_nothing_more()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        var monster = player.NearestMonster();
        (await AttemptAsync(player, Strike, monster)).Should().NotBe(ResultCode.Success);

        await ArmAsync(player, Strike);
        await player.CastOnAsync(Strike, monster, level: 50);
        (await player.ExpectAsync(401, f => f.U16(7) == Strike)).U8(9).Should().Be(1, "the level it learned");
    }

    [Test]
    public async Task Blows_asked_in_a_loop_come_no_faster()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        var monster = player.NearestMonster();
        await player.WalkToAsync(monster);
        player.Mark();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 4000)
        {
            player.Send(Frames.AttackFrame(player.Handle, 0));
            player.Send(Frames.AttackFrame(player.Handle, monster.Handle));
            await Task.Delay(100);
        }

        var blows = player.Received(Frames.AttackEvent).Where(f => f.U32(7) == player.Handle && f.U8(21) > 0).ToArray();
        blows.Should().NotBeEmpty();
        var pace = blows.Min(f => f.U16(17));
        blows.Length.Should().BeLessThanOrEqualTo((int)(watch.ElapsedMilliseconds / pace) + 1, $"one blow every {pace} ms");
    }

    private static async Task ArmAsync(Player player, int skill)
    {
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {skill} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, skill) == 1, $"the skill {skill}");
        await player.SettleAsync();
    }

    /// <summary>One cast beside the monster, whatever the answer.</summary>
    private static async Task<ResultCode> AttemptAsync(Player player, int skill, Seen monster)
    {
        await player.WalkToAsync(player.World.GetValueOrDefault(monster.Handle, monster));
        player.Mark();
        player.Cast(skill, monster.Handle);
        return await player.CastErrorAsync(skill);
    }
}
