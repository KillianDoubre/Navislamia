using Navislamia.E2ETests.Infrastructure;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What happens inside the two arenas: the fight of the deathmatch, and what heals there.</summary>
public sealed class ArenaTests : Scenario
{
    private static readonly TimeSpan Spell = TimeSpan.FromSeconds(14);

    /// <summary>A state that raises both maxima and leaves a wound to heal.</summary>
    private const string Wound = "/buff 4099 10";

    private const int Protection = 201085;

    [Test]
    public async Task A_deathmatch_is_won_counted_and_leaves_no_stain()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6900, 7700) }, new Setup { At = (6920, 7700) });
        var (winner, loser) = (players[0], players[1]);
        await winner.CommandAsync("/level 120");
        var experience = loser.Exp;
        await ToTheArenaAsync(players);

        // Protected at first, whoever strikes.
        loser.Mark();
        await MeetAsync(winner, loser);
        await winner.AttackAsync(loser.Handle);
        await loser.ExpectNothingAsync(101, f => f.U32(7) == winner.Handle && f.I32(22) > 0, TimeSpan.FromSeconds(2), "a blow under protection");

        await winner.UntilAsync(() => winner.Received(505).Concat(winner.Everything(505))
            .Any(f => f.U32(7) == winner.Handle && f.I32(13) == Protection && f.U32(19) == 0), "the end of the protection", TimeSpan.FromSeconds(25));
        await Task.Delay(1_000);
        Player.MarkAll(winner, loser);
        await MeetAsync(winner, loser);
        await winner.AttackAsync(loser.Handle);
        await loser.UntilAsync(() => loser.Hp <= 0, "the death", TimeSpan.FromSeconds(40));

        (await loser.LineAsync("@SYSTEM", "@9244", TimeSpan.FromSeconds(5))).Should().Contain(winner.Name).And.Contain(loser.Name);
        loser.Exp.Should().Be(experience, "nobody loses experience there");
        winner.Properties.GetValueOrDefault("immoral").Should().Be(0);
        await ScoreAsync(winner, kills: 1, deaths: 0);
        await ScoreAsync(loser, kills: 0, deaths: 1);

        // Up again in the arena, protected.
        loser.Mark();
        (await loser.AskAsync(513, loser.Handle, (sbyte)4)).Should().Be(ResultCode.Success);
        await loser.ExpectAsync(505, f => f.U32(7) == loser.Handle && f.I32(13) == Protection && f.U32(19) != 0, what: "the protection");
        loser.Hp.Should().BeGreaterThan(0);
        loser.X.Should().BeInRange(202_000, 208_000);
        loser.Y.Should().BeInRange(83_000, 88_000);

        // Leaving by the cable brings the player back where it entered, with its score.
        await loser.ReconnectAsync();
        loser.X.Should().BeApproximately(6_920, 60);
        await ScoreAsync(loser, kills: 0, deaths: 1);
    }

    [Test]
    public async Task The_tree_of_the_arena_heals_once_for_everybody()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (6900, 7760) });
        await player.CommandAsync("/level 60");
        await ToTheArenaAsync(player);
        await player.CommandAsync("/speed 1000");

        // The nearest tree, on foot.
        var trees = new[] { (204_492f, 85_848f), (204_528f, 85_047f), (205_374f, 85_376f), (205_489f, 84_621f), (205_794f, 86_007f), (206_137f, 85_016f) };
        foreach (var (x, y) in trees.OrderBy(t => MathF.Abs(t.Item1 - player.X) + MathF.Abs(t.Item2 - player.Y)))
        {
            if (Tree(player) is not null) break;
            await player.WalkAsync(x, y);
            await player.SettleAsync();
        }

        var tree = Tree(player)!;
        tree.Should().NotBeNull();
        await player.WalkToAsync(tree, 20);
        await player.CommandAsync(Wound);
        await player.UntilAsync(() => player.Hp < player.Properties["max_hp"], "something to heal");
        var before = player.Hp;
        player.Mark();
        player.Cast(64_815, tree.Handle);
        await player.ExpectAsync(401, f => f.U32(10) == player.Handle && f.U16(7) == 64_815 && f.U8(31) == 0, Spell, "the heal of the tree");
        await player.UntilAsync(() => player.Hp > before, "the life given back");
        await player.UntilAsync(() => Tree(player)?.Handle != tree.Handle, "the tree spent");
    }

    [Test]
    public async Task The_altars_of_the_huntaholic_heal_the_room()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6900, 7800) }, new Setup { Admin = true, At = (6900, 7800) });
        var (host, guest) = (players[0], players[1]);
        await Task.WhenAll(players.Select(async player =>
        {
            await player.CommandAsync("/level 60");
            player.Mark();
            player.Send(4250, 0);
            await player.ExpectAsync(12, timeout: Spell, what: "the lobby");
            await player.SettleAsync();
        }));
        host.Mark();
        (await host.AskAsync(4003, new Text("Autel" + host.Handle, 31), (byte)4, new Text("", 17))).Should().Be(ResultCode.Success);
        var room = (await host.ExpectAsync(4002, what: "the room")).I32(7);
        (await guest.AskAsync(4004, room, new Text("", 17))).Should().Be(ResultCode.Success);
        Player.MarkAll(players);
        host.Send(4011);
        await Task.WhenAll(players.Select(p => p.ExpectAsync(4009, timeout: TimeSpan.FromSeconds(18), what: "the hunt")));
        await Task.WhenAll(players.Select(p => p.SettleAsync()));

        // The area altar stands beside the entrance.
        await host.UntilAsync(() => Altar(host, 300_102) is not null, "the altar");
        var altar = Altar(host, 300_102)!;
        await host.WalkToAsync(altar, 20);
        await guest.WalkToAsync(Altar(guest, 300_102)!, 40);
        foreach (var player in players)
        {
            await player.CommandAsync(Wound);
            await player.UntilAsync(() => player.Hp < player.Properties["max_hp"], "something to heal");
        }

        var (mine, theirs) = (host.Hp, guest.Hp);
        Player.MarkAll(players);
        host.Cast(64_806, altar.Handle);
        await host.ExpectAsync(401, f => f.U16(7) == 64_806 && f.U8(31) == 4, Spell, "the first beat of the altar");
        await host.UntilAsync(() => host.Hp > mine, "the host healed");
        await guest.UntilAsync(() => guest.Hp > theirs, "the guest healed");
        await host.UntilAsync(() => Altar(host, 300_102) is null, "the altar spent");
        await guest.UntilAsync(() => Altar(guest, 300_102) is null, "the altar spent for the guest too");

        // It beats again three seconds later, for whoever is still wounded.
        await host.UntilAsync(() => host.Received(401).Count(f => f.U16(7) == 64_806 && f.U8(31) == 4) >= 2, "the second beat",
            TimeSpan.FromSeconds(8));
    }

    // ------------------------------------------------------------------------------------------------- the gestures

    private static Seen? Tree(Player player) => Altar(player, 126_001);

    private static Seen? Altar(Player player, int code) =>
        player.World.Values.FirstOrDefault(s => s.Kind == Seen.PropKind && Player.ResourceOf(s) == code);

    [Test]
    public async Task Nobody_opens_a_booth_nor_gathers_a_party_in_the_arena()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6900, 7600), Items = new[] { (601001, 5L) } }, new Setup { At = (6920, 7600) });
        await players[0].CommandAsync("/level 20");
        await ToTheArenaAsync(players);

        (await players[0].AskAsync(700, new Text("Ma boutique", 49), (byte)1, (ushort)1, players[0].Item(601001).Handle, 5, 10L))
            .Should().Be(ResultCode.NotActableInDeathmatch);
        players[0].Mark();
        players[0].Say("/pcreate Arene");
        (await players[0].LineAsync("@PARTY")).Should().Contain("DEATHMATCH");

        // Out again, both are as free as before.
        players[0].Mark();
        players[0].Send(4251);
        await players[0].ExpectAsync(12, timeout: Spell, what: "the way back");
        await players[0].SettleAsync();
        await players[0].WarpAsync(200910, 72985);
        (await players[0].AskAsync(700, new Text("Ma boutique", 49), (byte)1, (ushort)1, players[0].Item(601001).Handle, 5, 10L))
            .Should().Be(ResultCode.Success);
    }

    private static async Task ToTheArenaAsync(params Player[] players)
    {
        Player.MarkAll(players);
        foreach (var player in players) (await player.AskAsync(4250, 2)).Should().Be(ResultCode.Success);
        await Task.WhenAll(players.Select(p => p.ExpectAsync(12, timeout: Spell, what: "the arena")));
        await Task.WhenAll(players.Select(p => p.SettleAsync()));
    }

    private static async Task MeetAsync(Player one, Player other)
    {
        await one.CommandAsync($"/warp {(int)other.X} {(int)other.Y}");
        await one.UntilAsync(() => one.Sees(other), "the rival in view");
    }

    private static async Task ScoreAsync(Player player, int kills, int deaths)
    {
        player.Mark();
        player.Send(4252);
        var score = await player.ExpectAsync(4253, what: "the score");
        (score.I32(15), score.I32(19)).Should().Be((kills, deaths));
    }
}
