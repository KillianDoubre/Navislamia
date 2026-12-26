using Microsoft.EntityFrameworkCore;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>A modified client lying about where it is: the server keeps its own idea of it.</summary>
public sealed class CheatMoveTests : Scenario
{
    private const int Root = 6007, Stun = 6006, Mute = 6013, Heal = 3201, Potion = 602001;

    /// <summary>A free path of 560 units southwards, on the island.</summary>
    private static readonly (int X, int Y) Trail = (164474, 52932);

    [Test]
    public async Task A_run_of_small_teleports_gains_no_ground()
    {
        var (x, y) = Places.Quiet();
        var player = await EnterAsync(new Setup { At = (x, y) });

        // Each claim is within what one claim may be ahead: together they would be 6 000 units in a second.
        player.Mark();
        for (var i = 1; i <= 15; i++)
        {
            player.Send(Frames.MoveRequestFrame(player.Handle, x + 400 * i, y, Player.Tick(), x + 400 * i + 10, y));
            await Task.Delay(50);
        }

        (await player.ResultAsync(5)).Should().Be(ResultCode.AccessDenied);
        (await RestingPlaceAsync(player)).X.Should().BeInRange(x - 10, x + 700);
    }

    [Test]
    public async Task Region_and_location_updates_carry_nobody_away()
    {
        var (x, y) = Places.Quiet();
        var player = await EnterAsync(new Setup { At = (x, y) });

        for (var i = 1; i <= 40; i++)
        {
            if (i % 2 == 0) player.Send(Wire.Frame(7, Player.Tick(), x + 110f * i, (float)y, 0f, true));
            else player.Send(Wire.Frame(900, x + 110f * i, (float)y));
            await Task.Delay(20);
        }

        await player.SettleAsync();
        (await RestingPlaceAsync(player)).X.Should().BeInRange(x - 10, x + 700);
    }

    [Test]
    public async Task Impossible_positions_and_destinations_are_refused()
    {
        var (x, y) = Trail;
        var player = await EnterAsync(new Setup { At = (x, y) });

        foreach (var (fromX, toX) in new (float, float)[]
                 {
                     (float.NaN, x), (float.PositiveInfinity, x), (-1f, x), (800_000f, x), (x, float.NaN),
                     (x, float.NegativeInfinity), (x, -5f), (x, 700_001f)
                 })
            (await player.AskMoveAsync(fromX, y, toX, y)).Should().Be(ResultCode.AccessDenied, $"from {fromX} to {toX}");
        await player.SettleAsync();
        player.Mark();
        player.Send(Frames.MoveRequestFrame(player.Handle, x, y, Player.Tick(), x + 20_000, y));
        await player.ExpectNothingAsync(8, f => f.U32(11) == player.Handle && f.F32(19) > x + 1_000, what: "a walk across the map");

        await player.WalkAsync(x, y + 30);
        var place = await RestingPlaceAsync(player);
        (place.X, place.Y).Should().Be((x, y + 30), "an honest walk still works");
    }

    [Test]
    public async Task A_rooted_or_stunned_player_does_nothing_whatever_its_client_says()
    {
        var (x, y) = Trail;
        var player = await EnterAsync(new Setup { Admin = true, At = (x, y), Items = new[] { (Potion, 5L) } });
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {Heal} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Heal) == 1, "the heal");

        // Rooted in the middle of a walk: it stops there, and does not start again, but its hands are free.
        player.Mark();
        player.Send(Frames.MoveRequestFrame(player.Handle, x, y, Player.Tick(), x, y + 560));
        await player.ExpectAsync(8, f => f.U32(11) == player.Handle && f.U16(17) == 1, what: "the walk");
        await Task.Delay(500);
        player.Say($"/buff {Root} 1 30");
        await player.ExpectAsync(8, f => f.U32(11) == player.Handle && f.U16(17) == 0, what: "the stop of the root");
        (await player.AskMoveAsync(x, y + 20, x, y + 200)).Should().Be(ResultCode.NotActable);
        (await player.UseAsync(player.Item(Potion))).Should().Be(ResultCode.Success);

        player.Mark();
        player.Say($"/buff {Mute} 1 30");
        await player.ExpectAsync(505, f => f.I32(13) == Mute);
        player.Mark();
        player.Cast(Heal, player.Handle);
        (await player.CastErrorAsync(Heal)).Should().Be(ResultCode.NotActable, "silenced");

        player.Mark();
        player.Say($"/buff {Stun} 1 30");
        await player.ExpectAsync(505, f => f.I32(13) == Stun);
        await Task.Delay(1100);
        (await player.UseAsync(player.Item(Potion))).Should().Be(ResultCode.NotActable, "stunned");
        player.CountOf(Potion).Should().Be(4);
        (await RestingPlaceAsync(player)).Y.Should().BeInRange(y, y + 150, "half a second of walk");
    }

    [Test]
    public async Task A_player_does_not_walk_while_it_casts()
    {
        var (x, y) = Trail;
        var player = await EnterAsync(new Setup { Admin = true, At = (x, y) });
        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {Heal} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Heal) == 1, "the heal");

        player.Mark();
        player.Cast(Heal, player.Handle);
        (await player.CastErrorAsync(Heal)).Should().Be(ResultCode.Success);
        (await player.AskMoveAsync(x, y, x, y + 200)).Should().Be(ResultCode.NotActable);
        await player.ExpectAsync(401, f => f.U16(7) == Heal && f.U8(31) == 0, what: "the heal, all the same");

        await player.WalkAsync(x, y + 30);
    }

    [Test]
    public async Task A_slowed_walk_goes_on_slower_for_everybody()
    {
        var (x, y) = Trail;
        var players = await EnterAsync(new Setup { Admin = true, At = (x, y) }, new Setup { At = (x + 30, y) });
        var (walker, witness) = (players[0], players[1]);
        await witness.UntilAsync(() => witness.Sees(walker), "the walker");

        Player.MarkAll(players);
        walker.Send(Frames.MoveRequestFrame(walker.Handle, x, y, Player.Tick(), x, y + 400));
        var speed = (await walker.ExpectAsync(8, f => f.U32(11) == walker.Handle)).U8(16);
        await Task.Delay(300);
        Player.MarkAll(players);
        walker.Say("/buff 13024 1 30");

        var slower = await walker.ExpectAsync(8, f => f.U32(11) == walker.Handle && f.U16(17) == 1, what: "the rest of the walk");
        slower.U8(16).Should().BeLessThan(speed);
        (slower.F32(19), slower.F32(23)).Should().Be(((float)x, y + 400f), "to the same place");
        await witness.ExpectAsync(8, f => f.U32(11) == walker.Handle && f.U8(16) == slower.U8(16), what: "the same for the others");
    }

    [Test]
    public async Task A_creature_is_not_teleported_either()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround() });
        var card = await CreatureTests.TameAsync(player);
        await CreatureTests.FormAsync(player, card);
        var creature = await CreatureTests.SummonAsync(player, card);

        player.Mark();
        player.Send(Frames.MoveRequestFrame(creature.Handle, creature.X + 3000, creature.Y, Player.Tick(), creature.X + 3010, creature.Y));
        (await player.ResultAsync(5)).Should().Be(ResultCode.AccessDenied);
        var back = await player.ExpectAsync(8, f => f.U32(11) == creature.Handle, what: "the creature sent back");
        back.F32(19).Should().BeApproximately(creature.X, 100);

        player.Mark();
        for (var i = 1; i <= 10; i++)
            player.Send(Frames.MoveRequestFrame(creature.Handle, creature.X + 400 * i, creature.Y, Player.Tick(), creature.X + 400 * i + 5, creature.Y));
        (await player.ResultAsync(5)).Should().Be(ResultCode.AccessDenied, "nor by small teleports");

        await player.SettleAsync();
        creature = player.World[creature.Handle];
        player.Mark();
        player.Send(Frames.MoveRequestFrame(creature.Handle, creature.X, creature.Y, Player.Tick(), creature.X + 40, creature.Y));
        (await player.ExpectAsync(8, f => f.U32(11) == creature.Handle)).F32(19).Should().Be(creature.X + 40, "an honest walk");
    }

    [Test]
    public async Task Nothing_is_hit_cast_on_nor_opened_from_afar()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        var monster = player.Monsters.OrderByDescending(player.DistanceTo).First(m => Places.FightsBack(Player.ResourceOf(m)));
        if (player.DistanceTo(monster) < 200)
        {
            await player.WarpAsync((int)monster.X + 400, (int)monster.Y);
            monster = player.Monsters.OrderByDescending(player.DistanceTo).First(m => Places.FightsBack(Player.ResourceOf(m)));
        }

        player.DistanceTo(monster).Should().BeGreaterThan(150);

        await player.AttackAsync(monster.Handle);
        await player.ExpectNothingAsync(101, f => f.U32(7) == player.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(1.5), "a blow from afar");

        // A handle of nobody in view.
        player.Send(3002, 0x7FFF_0000u);
        await player.ExpectNothingAsync(3000);
    }

    /// <summary>Where the server saved the player once it left.</summary>
    private static async Task<(int X, int Y)> RestingPlaceAsync(Player player)
    {
        var id = (long)player.Handle;
        await player.DisconnectAsync();
        await using var db = GameWorld.Telecaster();
        var place = await db.Characters.Where(c => c.Id == id).Select(c => c.Position).SingleAsync();
        return (place[0], place[1]);
    }
}
