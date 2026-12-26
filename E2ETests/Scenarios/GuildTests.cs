namespace Navislamia.E2ETests.Scenarios;

/// <summary>Guilds from the officer's window to the destruction.</summary>
public sealed class GuildTests : Scenario
{
    private static int _names;
    internal static readonly Setup Founder = new() { Admin = true, At = (7431, 7722), Gold = 250_000 };
    internal static readonly Setup Beside = new() { At = (7450, 7722) };

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_guild_is_founded_joined_and_talks()
    {
        var players = await EnterAsync(Founder, Beside);
        var (leader, member) = (players[0], players[1]);
        var name = await FoundAsync(leader);
        await leader.UntilAsync(() => leader.Gold == 150_000, "the price of the guild");

        await JoinAsync(leader, member);
        await leader.LineAsync("@GUILD", $"NEW|{member.Name}|");

        leader.Mark();
        member.Say("bonjour la guilde", 0x0B);
        (await leader.ExpectAsync(22, f => LoadTest.Frames.ChatOf(f).Message == "bonjour la guilde", what: "the guild chat")).Should().NotBeEmpty();

        await member.ReconnectAsync();
        member.EverythingLines("@GUILD").Should().Contain(l => l.Contains(name), "the guild is kept");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_guild_is_refused_too_young_too_poor_or_under_a_taken_name()
    {
        var players = await EnterAsync(Founder, Founder, Founder with { Gold = 1_000 });
        var name = await FoundAsync(players[0]);

        await OpenWindowAsync(players[1]);
        await NameAsync(players[1], name);
        await players[1].ExpectAsync(3000, what: "the page of the taken name");
        players[1].Gold.Should().Be(250_000);

        await OpenWindowAsync(players[2]);
        await NameAsync(players[2], "Toopoor");
        await players[2].ExpectAsync(3000, what: "the page of the missing gold");
        players[2].Gold.Should().Be(1_000);
        // Without the window, the command does nothing.
        players[2].Say("/gcreate Nowindow");
        await Task.Delay(500);
        await using var db = GameWorld.Telecaster();
        db.Guilds.Count(g => g.Name == "Nowindow" || g.Name == "Toopoor").Should().Be(0);
        db.Guilds.Count(g => g.Name == name).Should().Be(1);
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Members_leave_are_kicked_and_the_lead_passes()
    {
        var players = await EnterAsync(Founder, Beside, Beside with { At = (7470, 7722) });
        var (leader, first, second) = (players[0], players[1], players[2]);
        await FoundAsync(leader);
        await JoinAsync(leader, first);
        await JoinAsync(leader, second);

        Player.MarkAll(players);
        second.Say($"/gkick {first.Name}");
        await first.ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Message.StartsWith("KICK|"), what: "a member kicks nobody");
        leader.Say($"/gkick {first.Name}");
        await first.LineAsync("@GUILD", "KICK|");

        leader.Say($"/gpromote {second.Name}");
        await second.LineAsync("@GUILD", "PROMOTE|");
        leader.Say("/gleave");
        await second.LineAsync("@GUILD", $"LEAVE|{leader.Name}|");

        await using var db = GameWorld.Telecaster();
        db.Characters.Where(c => c.Id == leader.Id || c.Id == first.Id).Select(c => c.GuildId).ToArray()
            .Should().OnlyContain(g => g == null || g == 0);
        db.Guilds.Count(g => g.LeaderId == second.Id).Should().Be(1);
    }

    private static async Task OpenWindowAsync(Player player)
    {
        await player.CommandAsync("/level 20");
        await player.TalkAsync(1012);
        await player.ChooseForPageAsync("create_guild_Deva()");
        player.Choose("show_guild_create()");
        await player.ExpectAsync(650, what: "the window that asks the name");
    }

    internal static async Task<string> FoundAsync(Player player)
    {
        var name = $"Guilde{Interlocked.Increment(ref _names)}x{player.Handle}";
        await OpenWindowAsync(player);
        await NameAsync(player, name);
        await player.LineAsync("@GUILD", $"GINFO|");
        return name;
    }

    /// <summary>Types the name in the window and confirms the page that follows.</summary>
    private static async Task NameAsync(Player player, string name)
    {
        player.Mark();
        player.Say($"/gcreate {name}");
        var page = Dialog.Read(await player.ExpectAsync(3000, what: "the page that confirms the name"));
        player.Mark();
        player.Choose(page.Menu.First(m => m.Trigger.StartsWith("create_guild_main(")).Trigger);
    }

    internal static async Task JoinAsync(Player leader, Player member)
    {
        member.Mark();
        leader.Say($"/ginvite {member.Name}");
        var invitation = (await member.LineAsync("@GUILD", "INVITE|")).Split('|');
        member.Say($"/gjoin {invitation[3]} {invitation[4]}");
        await member.LineAsync("@GUILD", "JOIN|");
    }
}
