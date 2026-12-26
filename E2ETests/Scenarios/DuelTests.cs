namespace Navislamia.E2ETests.Scenarios;

/// <summary>Player against player: the duel of the request window, and the PK mode.</summary>
public sealed class DuelTests : Scenario
{
    private const uint Competing = 1u << 21, PkOn = 1u << 11;
    private static readonly TimeSpan Countdown = TimeSpan.FromSeconds(14);

    [Test]
    public async Task A_duel_is_fought_to_the_end_and_the_loser_comes_back()
    {
        var (winner, loser) = await RivalsAsync();
        await StartAsync(winner, loser);

        (winner.Status & Competing).Should().NotBe(0, "the client only attacks a competing player");
        (loser.Status & Competing).Should().NotBe(0);

        Player.MarkAll(winner, loser);
        await winner.AttackAsync(loser.Handle);
        var (damage, left) = await winner.ExpectSwingAsync(winner.Handle, loser.Handle);
        await loser.ExpectSwingAsync(winner.Handle, loser.Handle);
        left.Should().BeGreaterThanOrEqualTo(0);

        var end = await winner.ExpectAsync(4506, timeout: TimeSpan.FromSeconds(40), what: "the end of the duel");
        end.U8(8).Should().Be(0, "the loser died");
        end.Ascii(9, 31).Should().Be(winner.Name);
        end.Ascii(40, 31).Should().Be(loser.Name);
        await winner.UntilAsync(() => (winner.Status & Competing) == 0, "the duel status to end");

        // RT_Compete.
        (await loser.AskAsync(513, loser.Handle, (sbyte)3)).Should().Be(ResultCode.Success);
        await loser.UntilAsync(() => loser.Hp > 0, "the loser on their feet");
    }

    [Test]
    public async Task A_bow_in_a_duel_aims_and_spends_its_arrows()
    {
        const int bow = 108101, arrow = 100001;
        const byte aiming = 2;
        var (archer, target) = await RivalsAsync((bow, 1L), (arrow, 3L));
        await target.CommandAsync("/level 150");
        (await archer.EquipAsync(archer.Item(bow), 0)).Should().Be(ResultCode.Success);
        await StartAsync(archer, target);

        await archer.AttackAsync(target.Handle);
        (await archer.ExpectAsync(102, what: "no arrow, no shot")).I32(15).Should().Be(32);
        (await archer.EquipAsync(archer.Item(arrow), 1)).Should().Be(ResultCode.Success);
        await archer.AttackAsync(target.Handle);
        await archer.UntilAsync(() => archer.CountOf(arrow) == 0, "three shots", TimeSpan.FromSeconds(20));

        // The target sees each arrow nocked, then shot.
        var turns = target.Everything(101).Where(f => f.U32(7) == archer.Handle && f.U8(19) is aiming or 3).Select(f => f.U8(21)).ToArray();
        turns.Should().Equal((byte)0, (byte)1, (byte)0, (byte)1, (byte)0, (byte)1);
        archer.Mark();
        await archer.ExpectNothingAsync(101, f => f.U32(7) == archer.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(2.5), "a shot without an arrow");
        (await Saved.OfAsync(archer)).InBag(arrow).Should().Be(0);
    }

    [Test]
    public async Task A_refused_duel_starts_nothing()
    {
        var (one, two) = await RivalsAsync();
        two.Mark();
        (await one.AskAsync(4500, (sbyte)0, new Text(two.Name, 31))).Should().Be(ResultCode.Success);
        (await two.ExpectAsync(4501)).Ascii(8, 31).Should().Be(one.Name);

        two.Send(4502, (sbyte)0, (sbyte)1);

        (await one.ExpectAsync(4503)).U8(8).Should().Be(1);
        await one.ExpectNothingAsync(4504);
        (one.Status & Competing).Should().Be(0);
    }

    [Test]
    public async Task A_duel_is_refused_in_town_and_against_nobody()
    {
        var players = await EnterAsync(new Setup { At = (7030, 6990) }, new Setup { At = (7060, 6990) });

        (await players[0].AskAsync(4500, (sbyte)0, new Text(players[1].Name, 31))).Should().Be(ResultCode.NotInCompetablePlace);
        (await players[0].AskAsync(4500, (sbyte)0, new Text("Personne", 31))).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task Leaving_the_game_loses_the_duel()
    {
        var (one, two) = await RivalsAsync();
        await StartAsync(one, two);

        one.Mark();
        await two.DisconnectAsync();

        (await one.ExpectAsync(4506)).Ascii(9, 31).Should().Be(one.Name);
        await one.UntilAsync(() => (one.Status & Competing) == 0, "the duel status to end");
    }

    [Test]
    public async Task Without_a_duel_or_pk_a_player_cannot_be_hit()
    {
        var (one, two) = await RivalsAsync();

        await one.AttackAsync(two.Handle);

        await two.ExpectNothingAsync(101, f => f.U32(7) == one.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Pk_mode_turns_on_after_its_countdown_and_makes_the_hits_land()
    {
        var (killer, victim) = await RivalsAsync();
        victim.Mark();
        (await killer.AskAsync(800)).Should().Be(ResultCode.Success);
        await victim.ExpectAsync(500, f => f.U32(7) == killer.Handle && (f.U32(11) & PkOn) != 0, Countdown, "the PK status");

        await killer.AttackAsync(victim.Handle);
        await victim.ExpectSwingAsync(killer.Handle, victim.Handle);

        // Killed in the open: the resurrection in town.
        await victim.UntilAsync(() => victim.Hp <= 0, "the victim's death", TimeSpan.FromSeconds(40));
        (await victim.AskAsync(513, victim.Handle, (sbyte)0)).Should().Be(ResultCode.Success);
        await victim.UntilAsync(() => victim.Hp > 0, "the victim back in town");
    }

    [Test]
    public async Task A_murderer_keeps_the_stain_and_the_mode_ends_after_its_delay()
    {
        var (killer, victim) = await RivalsAsync();
        (await killer.AskAsync(800)).Should().Be(ResultCode.Success);
        (await killer.AskAsync(800)).Should().Be(ResultCode.NotActable, "a second request cancels the first");
        (await killer.AskAsync(800)).Should().Be(ResultCode.Success);
        await killer.UntilAsync(() => (killer.Status & PkOn) != 0, "the PK mode", Countdown);

        await killer.AttackAsync(victim.Handle);
        await victim.UntilAsync(() => victim.Hp <= 0, "the victim's death", TimeSpan.FromSeconds(40));
        await killer.UntilAsync(() => killer.Properties.GetValueOrDefault("immoral") >= 1_000_000, "a hundred points of immorality");
        var stain = killer.Properties["immoral"];
        victim.Properties.GetValueOrDefault("immoral").Should().Be(0);

        (await killer.AskAsync(801)).Should().Be(ResultCode.Success);
        (killer.Status & PkOn).Should().NotBe(0, "the mode does not drop at once");
        (await killer.AskAsync(801)).Should().Be(ResultCode.NotActable);
        await killer.UntilAsync(() => (killer.Status & PkOn) == 0, "the end of the mode", TimeSpan.FromSeconds(34));

        await killer.ReconnectAsync();
        await killer.UntilAsync(() => killer.Properties.GetValueOrDefault("immoral") > 0, "the stain after a reconnection");
        killer.Properties["immoral"].Should().BeInRange(stain - 100_000, stain);
    }

    /// <summary>The stronger player first, both side by side in a field.</summary>
    private async Task<(Player Strong, Player Weak)> RivalsAsync(params (int, long)[] items)
    {
        var (x, y) = Places.Field();
        var players = await EnterAsync(new Setup { Admin = true, At = (x, y), Items = items }, new Setup { Admin = items.Length > 0, At = (x + 10, y) });
        await players[0].CommandAsync("/level 120");
        await players[0].UntilAsync(() => players[0].Level == 120, "the level");
        await players[0].UntilAsync(() => players[0].Sees(players[1]), "the rival");
        return (players[0], players[1]);
    }

    private static async Task StartAsync(Player requester, Player requestee)
    {
        requestee.Mark();
        (await requester.AskAsync(4500, (sbyte)0, new Text(requestee.Name, 31))).Should().Be(ResultCode.Success);
        (await requestee.ExpectAsync(4501)).Ascii(8, 31).Should().Be(requester.Name);
        requester.Mark();
        requestee.Send(4502, (sbyte)0, (sbyte)0);
        (await requester.ExpectAsync(4503)).U8(8).Should().Be(0);
        (await requester.ExpectAsync(4504, what: "the countdown")).U32(39).Should().Be(requestee.Handle);
        await requester.ExpectAsync(4505, timeout: Countdown, what: "the start of the duel");
    }
}
