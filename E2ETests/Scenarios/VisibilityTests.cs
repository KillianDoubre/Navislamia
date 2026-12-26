namespace Navislamia.E2ETests.Scenarios;

public sealed class VisibilityTests : Scenario
{
    [Test]
    public async Task Two_players_see_each_other_come_and_go()
    {
        var players = await EnterAsync(new Setup { At = (7300, 7000) }, new Setup { At = (7350, 7000) });
        var (one, two) = (players[0], players[1]);

        await one.UntilAsync(() => one.Sees(two), "seeing the other");
        await two.UntilAsync(() => two.Sees(one), "being seen");

        await two.DisconnectAsync();
        await one.UntilAsync(() => !one.Sees(two), "the departure");
    }

    [Test]
    public async Task Walking_away_leaves_the_view_and_coming_back_enters_it()
    {
        var players = await EnterAsync(new Setup { At = (164474, 52932) }, new Setup { At = (164500, 52932) });
        var (one, two) = (players[0], players[1]);
        await one.UntilAsync(() => one.Sees(two), "seeing the other");

        one.Mark();
        await two.WalkAsync(164474, 53200);
        await one.ExpectAsync(8, f => f.U32(11) == two.Handle, what: "the walk of the other");
        await two.WalkAsync(164474, 53500);
        await two.WalkAsync(164474, 53700);
        await one.UntilAsync(() => !one.Sees(two), "the other out of view", TimeSpan.FromSeconds(4));

        await two.WalkAsync(164474, 53400);
        await two.WalkAsync(164474, 53100);
        await one.UntilAsync(() => one.Sees(two), "the other back");
    }

    [Test]
    public async Task Emotions_equipment_and_sitting_are_seen_by_the_others()
    {
        var players = await EnterAsync(new Setup { At = (7300, 7300), Items = new[] { (103101, 1L) } }, new Setup { At = (7330, 7300) });
        var (actor, witness) = (players[0], players[1]);
        await witness.UntilAsync(() => witness.Sees(actor), "the actor");

        witness.Mark();
        actor.Send(1202, 5);
        (await witness.ExpectAsync(1201, f => f.U32(7) == actor.Handle)).I32(11).Should().Be(5);

        witness.Mark();
        (await actor.EquipAsync(actor.Item(103101), 0)).Should().Be(ResultCode.Success);
        await witness.ExpectAsync(202, f => f.U32(7) == actor.Handle && f.I32(11) == 103101, what: "the new weapon on the model");

        witness.Mark();
        actor.Say("/sitdown");
        await witness.ExpectAsync(500, f => f.U32(7) == actor.Handle && (f.U32(11) & (1 << 8)) != 0, what: "the sitting status");
    }

    [Test]
    public async Task A_gm_warp_leaves_everything_behind()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.DevaTown });
        var before = player.Npcs.Select(n => n.Handle).ToArray();
        before.Should().NotBeEmpty();

        await player.WarpAsync(173332, 52500);

        player.World.Keys.Should().NotIntersectWith(before);
        player.Npcs.Should().NotBeEmpty();
        player.World.Values.Should().OnlyContain(o => player.DistanceTo(o) < 900);
    }

    [Test]
    public async Task A_forged_walk_neither_moves_the_player_nor_somebody_else()
    {
        var players = await EnterAsync(new Setup { At = (6700, 7000) }, new Setup { At = (6730, 7000) });
        var (cheat, victim) = (players[0], players[1]);
        await victim.UntilAsync(() => victim.Sees(cheat), "each other");

        victim.Mark();
        cheat.Send(LoadTest.Frames.MoveRequestFrame(victim.Handle, 6730, 7000, Player.Tick(), 6900, 7000));
        await victim.ExpectNothingAsync(8, f => f.U32(11) == victim.Handle, what: "a walk of its own it never asked");

        // A claimed position 5 000 units away.
        (await cheat.AskMoveAsync(11700, 7000, 11750, 7000)).Should().Be(ResultCode.AccessDenied);
    }
}
