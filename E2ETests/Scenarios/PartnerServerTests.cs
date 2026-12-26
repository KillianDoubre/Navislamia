namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// The login and upload servers the game server leans on: the emblem of a guild goes through the second, and either
/// may restart under a running world. Alone: nobody may be logging in while a line is cut.
/// </summary>
[NonParallelizable]
public sealed class PartnerServerTests : Scenario
{
    private const ushort UploadAsked = 50003;
    private const ushort Uploaded = 50009;
    private const ushort IconWindow = 652;

    private static async Task<int> GuildOfAsync(Player player)
    {
        await using var db = GameWorld.Telecaster();
        return (int)db.Characters.Single(c => c.Id == player.Id).GuildId!.Value;
    }

    private static byte[] Upload(int guild, string file, int size = 2_048, bool banner = false) =>
        Wire.Frame(Uploaded, guild, size, (byte)file.Length, banner, System.Text.Encoding.ASCII.GetBytes(file));

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_emblem_of_a_guild_is_asked_for_uploaded_and_shown()
    {
        var players = await EnterAsync(GuildTests.Founder, new Setup());
        var (leader, other) = (players[0], players[1]);
        await GuildTests.FoundAsync(leader);
        var guild = await GuildOfAsync(leader);

        // Nobody asked for it: the line changes nothing.
        await GameWorld.UploadLine.SayAsync(Upload(guild, "forged.jpg"));
        await Task.Delay(300);
        leader.Say($"/gicon {guild}");
        (await leader.LineAsync("@GUILD", $"GICON|{guild}|")).Should().NotContain("forged");

        leader.Say("/gupdateicon");
        var window = await leader.ExpectAsync(IconWindow, what: "the upload window");
        window.Length.Should().Be(51);
        var request = GameWorld.UploadLine.Asked(UploadAsked).Last(f => f.I32(15) == guild);
        (request.I32(7), request.I32(11), request.I32(19), request.U8(23)).Should()
            .Be((window.I32(7), window.I32(11), window.I32(15), (byte)0), "both servers hold the same password");

        // Neither a path, nor the other picture, nor another guild's.
        await GameWorld.UploadLine.SayAsync(Upload(guild, "../secret.jpg"));
        await GameWorld.UploadLine.SayAsync(Upload(guild, "banner.jpg", banner: true));
        await GameWorld.UploadLine.SayAsync(Upload(guild + 100_000, "icon.jpg"));
        await GameWorld.UploadLine.SayAsync(Upload(guild, "icon_1.jpg", 4_096));
        foreach (var player in players)
        {
            var line = await player.LineAsync("@GUILD", $"GICON|{guild}|");
            line.Should().Contain("icon_1.jpg").And.EndWith("|4096");
        }

        // The password is spent.
        await GameWorld.UploadLine.SayAsync(Upload(guild, "again.jpg"));
        await Task.Delay(300);
        other.Mark();
        other.Say($"/gicon {guild}");
        (await other.LineAsync("@GUILD", $"GICON|{guild}|")).Should().Contain("icon_1.jpg");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Only_the_guild_s_officers_change_its_emblem()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Beside);
        var (leader, member) = (players[0], players[1]);
        await GuildTests.FoundAsync(leader);
        await GuildTests.JoinAsync(leader, member);
        var guild = await GuildOfAsync(leader);

        member.Mark();
        member.Say("/gupdateicon");
        member.Say("/gupdatebanner");
        await member.ExpectNothingAsync(IconWindow, _ => true, during: TimeSpan.FromMilliseconds(500));
        GameWorld.UploadLine.Asked(UploadAsked).Should().NotContain(f => f.I32(15) == guild);
    }

    [Test]
    public async Task An_account_that_goes_to_another_game_server_is_disconnected_from_this_one()
    {
        const ushort Kick = 20013, Unknown = 20014;
        var players = await EnterAsync(new Setup(), new Setup());
        await GameWorld.AuthLine.SayAsync(Wire.Frame(Kick, new Text(players[0].Account, 61), 0));
        await players[0].UntilAsync(() => !players[0].Connected, "the end of the connection");
        players[1].Connected.Should().BeTrue();

        await GameWorld.AuthLine.SayAsync(Wire.Frame(Kick, new Text("nobody", 61), 0));
        for (var i = 0; i < 50 && !GameWorld.AuthLine.Asked(Unknown).Any(); i++) await Task.Delay(100);
        GameWorld.AuthLine.Asked(Unknown).Should().ContainSingle(f => f.Ascii(7, 61) == "nobody");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_restarted_partner_is_called_again()
    {
        var (auth, upload) = (GameWorld.AuthLine.Lines, GameWorld.UploadLine.Lines);
        GameWorld.AuthLine.Cut();
        GameWorld.UploadLine.Cut();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (GameWorld.AuthLine.Lines == auth || GameWorld.UploadLine.Lines == upload)
        {
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "both lines come back");
            await Task.Delay(100);
        }

        // The game server has said its name again: a player logs in through it.
        await Player.WaitForServerListAsync(TimeSpan.FromSeconds(15));
        var leader = await EnterAsync(GuildTests.Founder);
        await GuildTests.FoundAsync(leader);
        leader.Say("/gupdateicon");
        await leader.ExpectAsync(IconWindow, what: "the upload window");
    }
}
