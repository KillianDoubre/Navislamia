namespace Navislamia.E2ETests.Scenarios;

public sealed class ChatTests : Scenario
{
    [Test]
    public async Task Local_chat_reaches_the_speaker_and_the_players_in_view_only()
    {
        var players = await EnterAsync(new Setup { At = (7000, 6600) }, new Setup { At = (7050, 6600) },
            new Setup { At = (9000, 8100) });
        var (speaker, near, far) = (players[0], players[1], players[2]);
        await speaker.UntilAsync(() => speaker.Sees(near), "the neighbour in view");

        Player.MarkAll(near, far);
        speaker.Say("bonjour");

        await speaker.ExpectAsync(21, f => f.U32(7) == speaker.Handle);
        await near.ExpectAsync(21, f => f.U32(7) == speaker.Handle);
        await far.ExpectNothingAsync(21, f => f.U32(7) == speaker.Handle);
    }

    [Test]
    public async Task Global_chat_reaches_everybody()
    {
        var players = await EnterAsync(new Setup { At = Places.DevaTown }, new Setup());

        players[1].Mark();
        players[0].Say("tout le monde", type: 4);

        (await players[1].LineAsync(players[0].Name)).Should().Be("tout le monde");
    }

    [Test]
    public async Task Who_speaks_to_everybody_too_fast_is_held_back()
    {
        const byte coolTime = 1, shout = 1, global = 4;
        var players = await EnterAsync(new Setup { At = (7000, 6600) }, new Setup { At = (9000, 8100) }, new Setup { Admin = true });
        var (speaker, far, staff) = (players[0], players[1], players[2]);

        far.Mark();
        speaker.Send(LoadTest.Frames.ChatFrame("<b>ch?ri", shout).Select(b => b == (byte)'?' ? (byte)0xE9 : b).ToArray());
        var heard = await far.ExpectAsync(21, f => f.U32(7) == speaker.Handle, what: "a shout from beyond the view");
        heard[13..21].Should().Equal([(byte)'(', (byte)'b', (byte)')', (byte)'c', (byte)'h', 0xE9, (byte)'r', (byte)'i']);

        far.Mark();
        speaker.Say("encore", global);
        var refusal = await speaker.ExpectAsync(24, what: "the refusal of a line too soon");
        (refusal.Length, refusal.U8(7), refusal.I32(9)).Should().Be((17, global, coolTime));
        await far.ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Sender == speaker.Name);
        await Task.Delay(TimeSpan.FromSeconds(3));
        speaker.Say("encore", global);
        (await far.LineAsync(speaker.Name)).Should().Be("encore");

        // The staff speaks as it wants.
        far.Mark();
        staff.Say("un", global);
        staff.Say("deux", global);
        await far.LineAsync(staff.Name, "deux");
    }

    [Test]
    public async Task A_whisper_goes_to_its_target_alone_and_is_acknowledged()
    {
        var players = await EnterAsync(new Setup(), new Setup(), new Setup());

        Player.MarkAll(players);
        players[0].Whisper(players[1].Name, "secret");

        (await players[0].ResultAsync(20)).Should().Be(ResultCode.Success);
        (await players[1].LineAsync(players[0].Name)).Should().Be("secret");
        await players[2].ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Message == "secret");
    }

    [Test]
    public async Task A_whisper_to_nobody_is_answered()
    {
        var player = await EnterAsync();

        player.Whisper("Personne", "hello");

        (await player.ResultAsync(20)).Should().Be(ResultCode.NotExist);
    }

    [Test]
    public async Task Friends_follow_each_other_online_and_survive_a_reconnection()
    {
        var players = await EnterAsync(new Setup(), new Setup());
        var (one, two) = (players[0], players[1]);

        one.Say($"/add_friend {two.Name}");
        (await one.LineAsync("@FRIEND", "FLIST|")).Should().Be($"FLIST|{two.Name}|1|");

        one.Mark();
        await two.DisconnectAsync();
        (await one.LineAsync("@FRIEND", "FSTATUS|")).Should().Be($"FSTATUS|{two.Name}|0|");

        one.Mark();
        await two.ConnectAsync();
        await two.EnterWorldAsync();
        (await one.LineAsync("@FRIEND", "FSTATUS|")).Should().Be($"FSTATUS|{two.Name}|1|");

        await one.ReconnectAsync();
        one.EverythingLines("@FRIEND").Should().Contain($"FLIST|{two.Name}|1|");
    }

    [Test]
    public async Task A_friend_is_found_away_and_taken_off_the_list()
    {
        var players = await EnterAsync(new Setup(), new Setup());
        var (one, two) = (players[0], players[1]);
        foreach (var (name, why) in new[] { (one.Name, "oneself"), ("Personne", "nobody"), ("abc", "too short") })
        {
            one.Mark();
            one.Say($"/add_friend {name}");
            (await one.LineAsync("@FRIEND")).Should().StartWith("@", why);
        }

        one.Say($"/add_friend {two.Name}");
        await one.LineAsync("@FRIEND", "FLIST|");
        await two.DisconnectAsync();
        await one.ReconnectAsync();
        one.EverythingLines("@FRIEND").Should().Contain($"FLIST|{two.Name}|0|");

        one.Mark();
        one.Say($"/del_friend {two.Name}");
        (await one.LineAsync("@FRIEND", "FLIST|")).Should().Be("FLIST|");
        await one.ReconnectAsync();
        one.EverythingLines("@FRIEND").Last(l => l.StartsWith("FLIST")).Should().Be("FLIST|");
    }

    [Test]
    public async Task A_blocked_player_cannot_whisper()
    {
        var players = await EnterAsync(new Setup(), new Setup());
        players[0].Say($"/add_denial {players[1].Name}");
        await players[0].LineAsync("@FRIEND", "DLIST|");

        players[1].Whisper(players[0].Name, "coucou");
        (await players[1].ResultAsync(20)).Should().Be(ResultCode.AccessDenied);

        players[0].Say($"/del_denial {players[1].Name}");
        await players[0].LineAsync("@FRIEND", "DLIST|");
        players[1].Whisper(players[0].Name, "coucou");
        (await players[1].ResultAsync(20)).Should().Be(ResultCode.Success);
    }

    [Test]
    public async Task A_player_command_a_player_may_not_use_is_unknown_and_never_said_aloud()
    {
        var players = await EnterAsync(new Setup { At = (6900, 6700) }, new Setup { At = (6920, 6700) });

        players[1].Mark();
        var refused = await players[0].CommandAsync("/gold 5000");
        var unknown = await players[0].CommandAsync("/nimportequoi 5000");

        refused.Replace("gold", "").Should().Be(unknown.Replace("nimportequoi", ""));
        players[0].Gold.Should().Be(0);
        await players[1].ExpectNothingAsync(21, f => f.U32(7) == players[0].Handle);
    }
}
