namespace Navislamia.E2ETests.Scenarios;

/// <summary>The party window's commands, and what its members share of a kill.</summary>
public sealed class PartyTests : Scenario
{
    [Test]
    public async Task A_party_is_formed_promoted_left_and_disbanded()
    {
        var players = await EnterAsync(new Setup(), new Setup(), new Setup());
        var (one, two, three) = (players[0], players[1], players[2]);
        await Player.FormPartyAsync(one, two, three);

        Player.MarkAll(two, three);
        one.Say($"/ppromote {two.Name}");
        await three.LineAsync("@PARTY", $"PROMOTE|{two.Name}|");

        three.Say("/pleave");
        await two.LineAsync("@PARTY", $"LEAVE|{three.Name}|");

        one.Mark();
        two.Say("/pdestroy");
        await one.LineAsync("@PARTY", "DESTROY|");
        one.Say("/plist");
        await one.ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Message.StartsWith("PINFO"));
    }

    [Test]
    public async Task Only_the_invited_may_join_and_a_kicked_member_is_out()
    {
        var players = await EnterAsync(new Setup(), new Setup(), new Setup());
        var (leader, member, stranger) = (players[0], players[1], players[2]);
        await Player.FormPartyAsync(leader, member);
        leader.Say("/plist");
        var id = (await leader.LineAsync("@PARTY", "PINFO|")).Split('|')[1];

        stranger.Say($"/pjoin {id} 1");
        await stranger.LineAsync("@PARTY", "HAS_NO_AUTHORITY");

        member.Mark();
        leader.Say($"/pkick {member.Name}");
        await member.LineAsync("@PARTY", "KICK|");
        member.Say("/pcreate Encore" + member.Name[^3..]);
        await member.LineAsync("@PARTY", "CREATE|");
    }

    [Test]
    public async Task A_party_survives_a_disconnection()
    {
        var players = await EnterAsync(new Setup(), new Setup());
        var (leader, member) = (players[0], players[1]);
        await Player.FormPartyAsync(leader, member);

        leader.Mark();
        await member.DisconnectAsync();
        await leader.LineAsync("@PARTY", $"LOGOUT|{member.Name}|");

        leader.Mark();
        await member.ConnectAsync();
        await member.EnterWorldAsync();
        await leader.LineAsync("@PARTY", "LOGIN|");
        member.EverythingLines("@PARTY").Should().Contain(l => l.StartsWith("PINFO|") && l.Contains(leader.Name));
    }

    [Test]
    public async Task Party_chat_reaches_the_party_only()
    {
        var players = await EnterAsync(new Setup(), new Setup(), new Setup());
        await Player.FormPartyAsync(players[0], players[1]);

        Player.MarkAll(players);
        players[0].Say("a nous deux", type: 10);

        (await players[1].LineAsync(players[0].Name)).Should().Be("a nous deux");
        await players[2].ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Sender == players[0].Name);
    }

    [Test]
    public async Task The_experience_of_a_kill_is_shared_with_the_members_close_to_it()
    {
        var (killer, near, far, monster) = await HuntingPartyAsync();
        var (before, away) = (near.Exp, far.Exp);

        await killer.SlayAsync(monster);

        await killer.UntilAsync(() => killer.Exp > 0, "the killer's experience");
        await near.UntilAsync(() => near.Exp > before, "the member's share");
        await Task.Delay(300);
        far.Exp.Should().Be(away, "the third member is out of reach");
    }

    [Test]
    public async Task A_stranger_who_never_hit_gets_nothing()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground });
        var (killer, stranger) = (players[0], players[1]);

        await killer.SlayAsync(killer.NearestMonster());

        await killer.UntilAsync(() => killer.Exp > 0, "the killer's experience");
        await Task.Delay(300);
        stranger.Exp.Should().Be(0);
    }

    [Test]
    public async Task In_monopoly_the_picker_keeps_the_item()
    {
        var (picker, other, item) = await LootAsync("monopoly");

        Player.MarkAll(picker, other);
        (await picker.TakeAsync(item)).Should().Be(ResultCode.Success);

        await picker.ExpectAsync(207);
        await other.ExpectNothingAsync(207);
    }

    [Test]
    public async Task In_linear_the_two_members_are_served_in_turn()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground });
        var (picker, other) = (players[0], players[1]);
        await Player.FormPartyAsync(picker, other);
        picker.Say("/pshare linear");
        await other.LineAsync("@PARTY", "MODE|2|");

        var served = new List<Player>();
        for (var i = 0; i < 2; i++)
        {
            var item = await DropAsync(picker);
            await picker.WalkToAsync(item, 5);
            await other.WalkToAsync(item, 60);
            Player.MarkAll(picker, other);
            picker.Send(204, picker.Handle, item.Handle);
            await picker.UntilAsync(() => picker.Received(207).Length + other.Received(207).Length > 0, "somebody receiving the item");
            // The result goes to whoever received it, the picker or not.
            served.Add(picker.Received(207).Length > 0 ? picker : other);
            await served[^1].ExpectResultAsync(204);
        }

        served.Should().BeEquivalentTo(new[] { picker, other });
    }

    [Test]
    public async Task In_random_nobody_is_served_twice_before_the_others()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground }, new Setup { At = ground });
        await Player.FormPartyAsync(players[0], players[1], players[2]);
        players[0].Say("/pshare random");
        await players[1].LineAsync("@PARTY", "MODE|1|");

        var served = new List<Player>();
        for (var i = 0; i < 3; i++)
        {
            var item = await DropAsync(players[0]);
            await players[0].WalkToAsync(item, 5);
            await players[1].WalkToAsync(item, 60);
            await players[2].WalkToAsync(item, 60);
            Player.MarkAll(players);
            players[0].Send(204, players[0].Handle, item.Handle);
            await players[0].UntilAsync(() => players.Any(p => p.Received(207).Length > 0), "somebody receiving the item");
            served.Add(players.Single(p => p.Received(207).Length > 0));
        }

        served.Should().BeEquivalentTo(players);
    }

    [Test]
    public async Task Gold_is_shared_between_the_members_close_to_the_picker()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { Admin = true, At = ground });
        var (picker, other) = (players[0], players[1]);
        await Player.FormPartyAsync(picker, other);

        var gold = await DropAsync(picker, gold: true);
        var amount = gold.Enter.I64(34);
        await picker.WarpAsync(gold.X, gold.Y);
        await other.WarpAsync(gold.X, gold.Y);
        (await picker.TakeAsync(gold)).Should().Be(ResultCode.Success);

        await other.UntilAsync(() => other.Gold > 0, "the member's share of the gold");
        (picker.Gold + other.Gold).Should().BeInRange(amount - 1, amount);
        Math.Abs(picker.Gold - other.Gold).Should().BeLessThanOrEqualTo(1);
    }

    /// <summary>A killer, a member at their side, a member in town, and a monster to kill.</summary>
    private async Task<(Player Killer, Player Near, Player Far, Seen Monster)> HuntingPartyAsync()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground }, new Setup { At = Places.DevaTown });
        await Player.FormPartyAsync(players[0], players[1], players[2]);
        return (players[0], players[1], players[2], players[0].NearestMonster());
    }

    private async Task<(Player Picker, Player Other, Seen Item)> LootAsync(string mode)
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground }, new Setup { At = ground });
        await Player.FormPartyAsync(players[0], players[1]);
        players[0].Say($"/pshare {mode}");
        await players[1].LineAsync("@PARTY", "MODE|");
        var item = await DropAsync(players[0]);
        await players[0].WalkToAsync(item, 5);
        return (players[0], players[1], item);
    }

    /// <summary>Kills monsters until one drops an item (or gold).</summary>
    internal static async Task<Seen> DropAsync(Player killer, bool gold = false)
    {
        for (var i = 0; i < 12; i++)
        {
            // A blow of the staff kills everything in view: what it dropped serves the next calls too.
            var drop = killer.World.Values.FirstOrDefault(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == 0 == gold);
            if (drop is not null) return drop;
            // An unlucky killer empties the ground before anything falls: the monsters come back.
            await killer.UntilAsync(() => killer.Monsters.Any(m => !killer.IsDead(m.Handle) && Places.FightsBack(Player.ResourceOf(m))),
                "a living monster", TimeSpan.FromSeconds(60));
            await killer.SlayAsync(killer.NearestMonster());
            await Task.Delay(300);
        }

        throw new AssertionException($"twelve monsters dropped nothing. {killer.Describe()}");
    }
}
