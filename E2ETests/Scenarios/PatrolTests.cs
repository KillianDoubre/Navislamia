namespace Navislamia.E2ETests.Scenarios;

/// <summary>The monsters that patrol, and those a player leads away.</summary>
public sealed class PatrolTests : Scenario
{
    private const int Frenzy = 4503;

    /// <summary>
    /// Patrol 1001, three guards who fight nobody, goes back and forth over 1 045 units at a walking pace: a player who
    /// stands still ahead of it sees it come, one who stands behind sees it go.
    /// </summary>
    [Test]
    public async Task A_patrol_comes_and_goes_before_a_player_who_stands_still()
    {
        const int guard = 1000050;
        const float road = 152670, middle = 77263;
        var player = await EnterAsync(new Setup { Admin = true, At = ((int)road, (int)middle) });
        await player.CommandAsync("/immortal");
        // Patrol 1002 walks 130 units away.
        Seen[] Guards() => player.Monsters.Where(m => Player.ResourceOf(m) == guard && Math.Abs(m.X - road) < 65).ToArray();

        // Where it is and which way it goes, with some road left before it turns.
        async Task<(float Y, int Way)> FindAsync()
        {
            for (var tries = 0; tries < 4; tries++)
            {
                await player.WarpAsync(road, middle);
                await player.UntilAsync(() => Guards().Length == 3, "the patrol on its road");
                var (at, to) = (Guards()[0].Enter.F32(16), Guards()[0].Y);
                if (Math.Abs(to - at) > 200) return (at, Math.Sign(to - at));
                await Task.Delay(TimeSpan.FromSeconds(14));
            }

            throw new AssertionException("the patrol does not walk");
        }

        var (y, way) = await FindAsync();
        await player.WarpAsync(road, y + way * 620);
        Guards().Should().BeEmpty();
        await player.UntilAsync(() => Guards().Length == 3, "the patrol in sight", TimeSpan.FromSeconds(15));
        foreach (var one in Guards())
            player.Received(8).Should().Contain(f => f.U32(11) == one.Handle && f.U8(16) == 40 / 7, "its walk came with it");

        (y, way) = await FindAsync();
        await player.WarpAsync(road, y - way * 460);
        Guards().Should().HaveCount(3);
        await player.UntilAsync(() => Guards().Length == 0, "the patrol gone", TimeSpan.FromSeconds(15));
    }

    /// <summary>Patrol 5110 shares all its hate: who strikes one of the five has them all on their back, and it stops.</summary>
    [Test]
    public async Task Who_strikes_one_of_a_patrol_fights_them_all()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/speed 1200");
        // Level 110: they would kill whoever entered the world among them.
        await player.WarpAsync(152565, 131912);
        await player.UntilAsync(() => player.Received(8).Any(f => player.World.TryGetValue(f.U32(11), out var m)
            && m.Kind == Seen.MonsterKind && f.U8(16) == 40 / 7), "the patrol on its way", TimeSpan.FromSeconds(30));
        var patrol = player.Received(8).Where(f => f.U32(11) != player.Handle && f.U8(16) is 40 / 7 or 40 / 7 * 3 / 2).Select(f => f.U32(11)).ToHashSet();
        var struck = player.World[patrol.First(player.World.ContainsKey)];

        await player.FightAsync(struck, timeout: TimeSpan.FromSeconds(40));

        uint[] Strikers() => player.Received(101).Where(f => f.U32(11) == player.Handle && f.U8(21) > 0).Select(f => f.U32(7)).Distinct().ToArray();
        await player.UntilAsync(() => Strikers().Length >= 3, "the others of the patrol striking too", TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// The creature farm of Rondo: the genie runs round and round on its own (route 3701, 30 a lap at the most), the
    /// gatekeepers stand, and none of them answers a blow.
    /// </summary>
    [Test]
    public async Task The_creatures_of_the_farm_go_round_or_stand_still()
    {
        const int genie = 1000077, gatekeeper = 1000079;
        var player = await EnterAsync(new Setup { Admin = true, At = (140000, 102760) });
        Seen? Of(int kind) => player.Monsters.FirstOrDefault(m => Player.ResourceOf(m) == kind);
        await player.UntilAsync(() => Of(genie) is not null && Of(gatekeeper) is not null, "the creatures of the farm");
        var handle = Of(genie)!.Handle;

        byte[][] Laps() => player.Everything(8).Where(f => f.U32(11) == handle && f.U16(17) == 8).ToArray();
        await player.UntilAsync(() => Laps().Length >= 1, "a whole lap in one walk", TimeSpan.FromSeconds(60));
        var lap = Laps()[0];
        (lap.F32(19), lap.F32(23)).Should().Be((139982f, 102767f), "from the last point straight to the first");
        lap.U8(16).Should().Be(115 / 7);

        player.Everything(8).Should().NotContain(f => player.World.ContainsKey(f.U32(11))
            && Player.ResourceOf(player.World[f.U32(11)]) == gatekeeper);
    }

    /// <summary>A monster led out of its sight remembers who did it, and goes into a frenzy when they come back at it.</summary>
    [Test]
    public async Task Who_hits_and_runs_comes_back_to_a_frenzy()
    {
        var ground = Places.ToughGround();
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 90");
        await player.CommandAsync("/speed 1700");
        await player.WarpAsync(ground.X, ground.Y);

        // The blow that would recall the hate may kill the monster, or its kind may have wandered off meanwhile.
        for (var attempt = 0; attempt < 3; attempt++)
            if (await LeadAwayAsync(player)) return;
        Assert.Fail($"state {Frenzy} on no monster that was led away");
    }

    /// <summary>Strikes a monster, runs until it gives up, comes back and strikes again: whether it went into a frenzy.</summary>
    private static async Task<bool> LeadAwayAsync(Player player)
    {
        var monster = player.NearestMonster();
        var kind = Player.ResourceOf(monster);
        // Half of the hate is forgotten, a hundred at least: a scratch would leave nothing to remember.
        await player.FightAsync(monster, () => player.Received(101).Where(f => f.U32(7) == player.Handle && f.U8(21) > 0).Sum(f => f.I32(22)) > 250);
        await player.AttackAsync(0);
        player.Send(150, player.Handle);
        var (x, y) = (player.X, player.Y);

        // A walk that ends in an obstacle is refused: the grounds are not open on every side.
        foreach (var (dx, dy) in new[] { (1000, 0), (-1000, 0), (0, 1000), (0, -1000) })
        {
            await player.WalkAsync(x + dx, y + dy);
            if (Math.Abs(player.X - x) + Math.Abs(player.Y - y) > 900) break;
        }

        await player.UntilAsync(() => !player.World.ContainsKey(monster.Handle), "the monster out of sight");
        await player.WalkAsync(x, y);

        // It is known by another handle now: every one of its kind gets a blow, until the frenzy.
        foreach (var candidate in player.Monsters.Where(m => Player.ResourceOf(m) == kind).OrderBy(m => player.DistanceTo(m)).ToArray())
        {
            await player.FightAsync(candidate);
            await player.AttackAsync(0);
            await Task.Delay(700);
            if (player.Everything(505).Any(f => f.U32(7) == candidate.Handle && f.U32(13) == Frenzy && f.U16(17) == 1)) return true;
        }

        return false;
    }
}
