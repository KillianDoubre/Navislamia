namespace Navislamia.E2ETests.Scenarios;

/// <summary>Deathmatch, HuntaHolic and the places a player is brought back from.</summary>
public sealed class InstanceTests : Scenario
{
    private static readonly TimeSpan Spell = TimeSpan.FromSeconds(14);

    [Test]
    public async Task The_deathmatch_is_entered_fought_and_left()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6800, 7700) }, new Setup { Admin = true, At = (6820, 7700) });
        foreach (var player in players) await player.CommandAsync("/level 30");
        Player.MarkAll(players);
        foreach (var player in players) (await player.AskAsync(4250, 2)).Should().Be(ResultCode.Success);
        await Task.WhenAll(players.Select(p => p.ExpectAsync(12, timeout: Spell, what: "the arena")));
        await Task.WhenAll(players.Select(p => p.SettleAsync()));

        players.Should().OnlyContain(p => p.Hp == p.Properties["max_hp"]);
        Player.MarkAll(players);
        foreach (var player in players) player.Send(4251);
        await Task.WhenAll(players.Select(p => p.ExpectAsync(12, timeout: Spell, what: "the way back")));
        foreach (var player in players) player.X.Should().BeApproximately(6810, 60, "back where the spell was cast");
    }

    /// <summary>The centres of the respawn boxes of the hunting ground.</summary>
    private static readonly (float X, float Y)[] Packs = LoadPacks();

    private static (float X, float Y)[] LoadPacks()
    {
        var file = Directory.GetFiles(Path.Combine(GameWorld.Repository(), "DevConsole"), "*untaholic*.json").Single();
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        return document.RootElement.EnumerateObject().First().Value.GetProperty("Huntaholics")[0].GetProperty("Tiers").EnumerateArray()
            .SelectMany(t => t.GetProperty("Respawns").EnumerateArray())
            .Select(r => ((r.GetProperty("Left").GetInt32() + r.GetProperty("Right").GetInt32()) / 2f,
                (r.GetProperty("Top").GetInt32() + r.GetProperty("Bottom").GetInt32()) / 2f)).Distinct().ToArray();
    }

    [Test]
    public async Task A_huntaholic_room_is_opened_hunted_and_left()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (6850, 7800) });
        await player.CommandAsync("/level 60");
        player.Mark();
        player.Send(4250, 0);
        await player.ExpectAsync(12, timeout: Spell, what: "the lobby");
        await player.SettleAsync();
        player.Layer.Should().BeGreaterThan((byte)0, "the layer of the bracket");

        player.Send(4000, 0);
        (await player.ExpectAsync(4001, what: "the rooms")).Length.Should().BeGreaterThanOrEqualTo(23);
        (await player.AskAsync(4003, new Text("Salle" + player.Handle, 31), (byte)4, new Text("", 17))).Should().Be(ResultCode.Success);
        player.Mark();
        player.Send(4011);
        await player.ExpectAsync(4012, what: "the countdown");
        await player.ExpectAsync(4009, timeout: TimeSpan.FromSeconds(16), what: "the hunt");
        await player.SettleAsync();

        // The nearest pack of the room, out of sight of the entrance.
        await player.CommandAsync("/speed 1000");
        foreach (var (x, y) in Packs.OrderBy(p => MathF.Abs(p.X - player.X) + MathF.Abs(p.Y - player.Y)))
        {
            if (player.Monsters.Any()) break;
            await player.WalkAsync(x, y);
        }

        player.Monsters.Should().NotBeEmpty();
        player.Mark();
        player.Say("/doit");
        await player.ExpectAsync(4007, what: "the score");

        player.Send(4005);
        await player.ExpectAsync(4006, what: "the result");
    }

    [Test]
    public async Task A_huntaholic_room_is_joined_with_its_password_and_the_whole_room_scores()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6850, 7800) }, new Setup { Admin = true, At = (6850, 7800) },
            new Setup { Admin = true, At = (6850, 7800) });
        var (host, guest, novice) = (players[0], players[1], players[2]);
        await host.CommandAsync("/level 60");
        await guest.CommandAsync("/level 60");
        await novice.CommandAsync("/level 100");
        await Task.WhenAll(players.Select(async player =>
        {
            player.Mark();
            player.Send(4250, 0);
            await player.ExpectAsync(12, timeout: Spell, what: "the lobby");
            await player.SettleAsync();
        }));

        // What no window lets a player ask.
        (await host.AskAsync(4003, new Text("Salle" + host.Handle, 31), (byte)5, new Text("", 17))).Should().Be(ResultCode.InvalidArgument, "a room of five");
        (await host.AskAsync(4000, -1)).Should().Be(ResultCode.InvalidArgument);
        (await guest.AskAsync(4004, 999_999, new Text("", 17))).Should().Be(ResultCode.NotExist);

        host.Mark();
        (await host.AskAsync(4003, new Text("Salle" + host.Handle, 31), (byte)4, new Text("clef", 17))).Should().Be(ResultCode.Success);
        var room = (await host.ExpectAsync(4002, what: "the room")).I32(7);

        guest.Mark();
        guest.Send(4000, 0);
        var list = await guest.ExpectAsync(4001, what: "the rooms");
        var line = Enumerable.Range(0, list.I32(15)).Select(i => 23 + 38 * i).Single(at => list.I32(at) == room);
        (list.U8(line + 35), list.U8(line + 36), list.U8(line + 37)).Should().Be(((byte)1, (byte)4, (byte)1), "one of four, locked");

        (await guest.AskAsync(4004, room, new Text("faux", 17))).Should().Be(ResultCode.InvalidPassword);
        (await novice.AskAsync(4004, room, new Text("clef", 17))).Should().Be(ResultCode.LimitTarget, "another bracket");
        host.Mark();
        (await guest.AskAsync(4004, room, new Text("clef", 17))).Should().Be(ResultCode.Success);
        (await host.ExpectAsync(4002, f => f.U8(42) == 2, what: "two in the room")).I32(7).Should().Be(room);
        (await guest.AskAsync(4004, room, new Text("clef", 17))).Should().Be(ResultCode.AlreadyExist);

        // The guest starts nothing; it leaves, comes back, and the hunt begins for both.
        Player.MarkAll(host, guest);
        guest.Send(4011);
        await host.ExpectNothingAsync(4012, during: TimeSpan.FromSeconds(1), what: "a countdown the host did not start");
        (await guest.AskAsync(4005)).Should().Be(ResultCode.Success);
        (await guest.AskAsync(4004, room, new Text("clef", 17))).Should().Be(ResultCode.Success);
        Player.MarkAll(host, guest);
        host.Send(4011);
        await guest.ExpectAsync(4012, what: "the countdown");
        (await novice.AskAsync(4004, room, new Text("clef", 17))).Should().Be(ResultCode.CoolTime, "nobody joins once it has started");
        await host.ExpectAsync(4009, timeout: TimeSpan.FromSeconds(16), what: "the hunt");
        await guest.ExpectAsync(4009, what: "the hunt");
        await Task.WhenAll(host.SettleAsync(), guest.SettleAsync());
        host.Layer.Should().Be(guest.Layer);
        host.Sees(guest).Should().BeTrue();

        await host.CommandAsync("/speed 1000");
        foreach (var (x, y) in Packs.OrderBy(p => MathF.Abs(p.X - host.X) + MathF.Abs(p.Y - host.Y)))
        {
            if (host.Monsters.Any()) break;
            await host.WalkAsync(x, y);
        }

        Player.MarkAll(host, guest);
        host.Say("/doit");
        var mine = await host.ExpectAsync(4007, what: "the score");
        var theirs = await guest.ExpectAsync(4007, what: "the score of the room");
        mine.I32(7).Should().BeGreaterThan(0);
        theirs.I32(7).Should().Be(0, "the kills are the host's");
        theirs.I32(11).Should().BeGreaterThan(0, "the score is the room's");

        // Giving up under the goal costs an entry and slows the walk.
        guest.Mark();
        guest.Send(4005);
        await guest.ExpectAsync(4006, what: "the result");
        await guest.ExpectAsync(505, f => f.U32(7) == guest.Handle && f.I32(13) == 313205, what: "the price of giving up");
        await guest.SettleAsync();
        host.Received(4006).Should().BeEmpty("the host still hunts");

        (await novice.AskAsync(4008)).Should().Be(ResultCode.Success);
        novice.Mark();
        novice.Send(4251);
        await novice.ExpectAsync(12, timeout: Spell, what: "the way out");
    }

    [Test]
    public async Task The_instance_games_score_is_answered()
    {
        // More points than any other scenario gives.
        var players = await EnterAsync(new Setup { Character = c => c.HuntaholicPoint = 9_000_000 },
            new Setup { Character = c => c.HuntaholicPoint = 9_500_000 }, new Setup());
        Player.MarkAll(players);
        var scores = new List<(int Points, int Rank)>();
        foreach (var player in players)
        {
            player.Send(4252);
            var score = await player.ExpectAsync(4253);
            score.Length.Should().Be(23);
            scores.Add((score.I32(7), score.I32(11)));
        }

        scores.Should().Equal((9_000_000, 2), (9_500_000, 1), (0, 0));
    }
}
