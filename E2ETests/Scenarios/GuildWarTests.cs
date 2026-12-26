using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What guilds do together: ranks, alliances, raids, sieges and the dungeon a siege wins.</summary>
public sealed class GuildWarTests : Scenario
{
    private const int RaidPortal = 130691, SiegePortal = 130791, EmptyPortal = 130491;
    private static readonly (int X, int Y) RaidDoor = (152083, 102820), SiegeDoor = (131020, 79435), EmptyDoor = (132790, 86940);
    private const int FirstRaidBoss = 9070012, SecondRaidBoss = 9060016;
    private const int Connector = 8000004, Core = 9050000, CoreGuardian = 8050002, PostGuardian = 8045002, EmptyGuardian = 8050001;
    private const int TakePost = 6905, FirstPost = 130751, SecondPost = 130752;

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_ranks_decide_what_a_member_may_do()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Beside, GuildTests.Beside with { At = (7470, 7722) });
        var (leader, officer, member) = (players[0], players[1], players[2]);
        var guild = await GuildTests.FoundAsync(leader);
        await GuildTests.JoinAsync(leader, officer);
        await GuildTests.JoinAsync(leader, member);

        // A newcomer has no right of its own.
        await RefusedAsync(officer, "/gnotice Rendez-vous ce soir");
        await RefusedAsync(officer, $"/gpermission {member.Name} 2");
        await RefusedAsync(officer, "/gpermissionset 2 32767");
        await RefusedAsync(officer, "/gdestroy");
        await RefusedAsync(officer, $"/gpromote {officer.Name}");

        // Tier 2 receives every right, the officer receives tier 2.
        leader.Say("/gpermissionset 2 32767");
        leader.Say("/gpermissionname 2 Officier");
        await leader.LineAsync("@GUILD", "GPERMISSION||");
        officer.Mark();
        leader.Say($"/gpermission {officer.Name} 2");
        await officer.LineAsync("@GUILD", $"CHANGE_PERMISSION|{officer.Name}|2|");

        member.Mark();
        officer.Say("/gnotice Rendez-vous ce soir");
        await member.LineAsync("@GUILD", "NOTICE|Rendez-vous ce soir");
        officer.Say($"/gmemo {member.Name} soigneur");
        await member.LineAsync("@GUILD", $"MEMO|{member.Name}|soigneur|");
        officer.Say("/gurl exemple.org");
        officer.Say("/gadvertise 1 60 On recrute");
        await member.LineAsync("@GUILD", "GADV|1|");
        // Nobody raises themselves, nor reaches the leader or their own equals.
        await RefusedAsync(officer, $"/gpermission {officer.Name} 6");
        await RefusedAsync(officer, $"/gpermission {member.Name} 2");
        await RefusedAsync(officer, $"/gpermission {leader.Name} 1");
        await RefusedAsync(officer, $"/gkick {leader.Name}");
        // The text of a notice is a field of a line the client splits.
        await RefusedAsync(officer, "/gnotice a|b");

        member.Mark();
        member.Say("/glist");
        await member.LineAsync("@SYSTEM", $"{guild} : On recrute");
        member.Say("/granking");
        await member.LineAsync("@SYSTEM", "1. ");
        member.Say("/ginfo");
        (await member.LineAsync("@GUILD", "GINFO|")).Should().Contain("Rendez-vous ce soir").And.EndWith("exemple.org");
        member.Say("/gwindow");
        await member.ExpectAsync(651, what: "the guild window");

        member.Mark();
        leader.Say("/gdestroy");
        await member.LineAsync("@GUILD", $"DESTROY|{guild}|");
        await using var db = GameWorld.Telecaster();
        db.Guilds.Count(g => g.Name == guild && g.DeletedOn == null).Should().Be(0);
        db.Characters.Where(c => c.Id == member.Id || c.Id == leader.Id).Select(c => c.GuildId).ToArray()
            .Should().OnlyContain(g => g == null);
        // Whoever left a guild waits before the next one.
        db.Characters.Single(c => c.Id == member.Id).GuildBlockTime.Should().BeAfter(DateTime.UtcNow.AddDays(6));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Guilds_ally_talk_and_part()
    {
        var players = await EnterAsync(GuildTests.Founder with { Gold = 5_000_000 }, GuildTests.Founder with { At = (7450, 7722) }, GuildTests.Beside with { At = (7470, 7722) });
        var (first, second, member) = (players[0], players[1], players[2]);
        var leading = await GuildTests.FoundAsync(first);
        var allied = await GuildTests.FoundAsync(second);
        await GuildTests.JoinAsync(second, member);
        await RefusedAsync(first, $"/gainvite {allied}");

        var name = $"Alliance{first.Handle}";
        await AllyAsync(first, name);

        // A plain member of the invited guild may not answer for it.
        second.Mark();
        first.Say($"/gainvite {allied}");
        var invitation = (await second.LineAsync("@ALLIANCE", "INVITE|")).Split('|');
        invitation[2].Should().Be(name);
        await RefusedAsync(member, $"/gajoin {invitation[3]} {invitation[4]}");
        await RefusedAsync(second, $"/gajoin {invitation[3]} {int.Parse(invitation[4]) + 1}");
        Player.MarkAll(players);
        second.Say($"/gajoin {invitation[3]} {invitation[4]}");
        await first.LineAsync("@ALLIANCE", $"JOIN|{name}|{allied}|");
        (await member.LineAsync("@GUILD", "AINFO|")).Should().Contain($"|{name}|2|");

        first.Mark();
        // The leading guild stays while another one is allied to it, and only it may dismiss.
        await RefusedAsync(first, "/galeave");
        await RefusedAsync(first, "/gadestroy");
        await RefusedAsync(second, $"/gakick {leading}");
        Player.MarkAll(players);
        first.Say($"/gakick {allied}");
        await member.LineAsync("@ALLIANCE", $"KICK|{name}|{allied}|");
        first.Say("/gadestroy");
        await first.LineAsync("@GUILD", $"DESTROY|{name}|");
        await using var db = GameWorld.Telecaster();
        db.Guilds.Where(g => g.Name == leading || g.Name == allied).Select(g => g.AllianceId).ToArray().Should().OnlyContain(a => a == null);
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_guild_raids_a_dungeon_in_two_parties()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Founder with { At = (7450, 7722) }, GuildTests.Founder with { At = (7470, 7722) });
        var (leader, second, stranger) = (players[0], players[1], players[2]);
        var guild = await GuildTests.FoundAsync(leader);
        await GuildTests.JoinAsync(leader, second);
        foreach (var player in players) await player.CommandAsync("/level 120");

        await RefusedAsync(leader, $"/graid {Places.SiegeDungeon}");
        await RefusedAsync(second, $"/graid {Places.RaidDungeon}");
        await TeamRefusedAsync(leader, "/rpcreate Assaut", "ERROR_NOT_RAID_GUILD");
        leader.Mark();
        leader.Say($"/graid {Places.RaidDungeon}");
        await leader.LineAsync("@GUILD", $"RAID_REGISTER|{Places.RaidDungeon}|");
        leader.Say("/rpcreate Assaut");
        await leader.LineAsync("@PARTY", "PINFO|");
        second.Mark();
        leader.Say($"/rp_ginvite {second.Name}");
        var invitation = (await second.LineAsync("@RAID", "RAID_GUILD_INVITE|")).Split('|');
        invitation[2].Should().Be("Assaut");
        await TeamRefusedAsync(second, $"/rp_gjoin {invitation[3]} {int.Parse(invitation[4]) + 1}", "HAS_NO_AUTHORITY");
        await TeamRefusedAsync(second, "/rp_gjoin 999999 1", "ERROR_INVALID_PARTY");
        await TeamRefusedAsync(leader, "/rpcreate Autre", "ERROR_ALREADY_PARTY_MEMBER");
        leader.Say("/gpermissionset 1 32767");
        await second.LineAsync("@GUILD", "GPERMISSION||32767|");
        second.Mark();
        second.Say($"/rp_gjoin {invitation[3]} {invitation[4]}");
        await second.LineAsync("@PARTY", "PINFO|");
        // Each party of the team sees the other one.
        (await second.LineAsync("@RAID", $"RAID_INFO|{invitation[3]}|2|{70_000_000 + Places.RaidDungeon}|1|")).Should().Contain($"|Assaut|{leader.Name}|");
        await leader.UntilAsync(() => leader.EverythingLines("@RAID").Any(l => l.StartsWith("RAID_INFO|") && l.Contains($"|Assaut_00|{second.Name}|")),
            "the second party in the team window");
        // The attack team's own chat, which nobody else hears.
        second.Say("on y va", 0x0C);
        await leader.ExpectAsync(22, f => LoadTest.Frames.ChatOf(f).Message == "on y va", what: "the attack team's chat");
        stranger.Everything(22).Should().NotContain(f => LoadTest.Frames.ChatOf(f).Message == "on y va");

        // The team's leader opens the raid; before that the portal is everybody's.
        await stranger.WarpAsync(RaidDoor.X, RaidDoor.Y);
        await DungeonTests.UseAsync(stranger, RaidPortal);
        await stranger.ExpectAsync(12, what: "the public dungeon");
        stranger.Layer.Should().Be(0);

        await leader.WarpAsync(RaidDoor.X, RaidDoor.Y);
        await second.WarpAsync(RaidDoor.X, RaidDoor.Y);
        await DungeonTests.UseAsync(leader, RaidPortal);
        await DungeonTests.ConfirmAsync(leader);
        await leader.ExpectAsync(12, what: "the raid");
        await leader.SettleAsync();
        leader.Layer.Should().BeGreaterThan((byte)1, "a guild raids on its own");
        await DungeonTests.UseAsync(second, RaidPortal);
        await second.ExpectAsync(12, what: "the raid of the other party");
        await second.SettleAsync();
        second.Layer.Should().Be(leader.Layer);

        await SlayBossAsync(leader, FirstRaidBoss, (223608, 105924));
        leader.EverythingLines("@RAID").Should().NotContain(l => l.StartsWith("RAID_RESULT"), "a boss still stands");
        Player.MarkAll(leader, second);
        await SlayBossAsync(leader, SecondRaidBoss, (220374, 107604));
        await leader.LineAsync("@RAID", "RAID_RESULT|SUCC|");
        await second.LineAsync("@RAID", "RAID_END|");
        await leader.UntilAsync(() => leader.Layer == 0, "the way back", TimeSpan.FromSeconds(10));

        await using var db = GameWorld.Telecaster();
        var id = db.Guilds.Single(g => g.Name == guild).Id;
        db.GuildRaids.Single(r => r.GuildId == id).BestTime.Should().BeGreaterThan(0);
        leader.Mark();
        leader.Say("/graidsiegetip");
        (await leader.LineAsync("@GUILD", "GRAIDSIEGETIP|1|")).Should().NotStartWith("GRAIDSIEGETIP|1|0|");

        // One completed raid a day.
        await TeamRefusedAsync(leader, "/rpcreate Encore", "ERROR_ALREADY_COMPLETE_RAID");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_guild_that_holds_a_dungeon_loses_it_to_the_raid_winner()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Founder with { At = (7450, 7722) });
        var (attacker, defender) = (players[0], players[1]);
        var (attack, defence) = (await GuildTests.FoundAsync(attacker), await GuildTests.FoundAsync(defender));
        foreach (var player in players) await player.CommandAsync("/level 120");
        await GrantAsync(Places.SiegeDungeon, SiegePortal, SiegeDoor, attacker, attack, defence);
        await JoinSiegeAsync(attacker, SiegePortal, SiegeDoor);
        await JoinSiegeAsync(defender, SiegePortal, SiegeDoor);
        (attacker.Layer, defender.Layer).Should().Be(((byte)1, (byte)1));
        attacker.DistanceTo(new Seen(0, 0, defender.X, defender.Y, Array.Empty<byte>())).Should().BeGreaterThan(1000, "each side has its door");

        // The connector is the prize of whoever holds the core: the attacker cannot touch it yet, nor the defender its own core.
        var connector = await SeeAsync(attacker, Connector);
        attacker.Mark();
        await attacker.AttackAsync(connector.Handle);
        (await attacker.ExpectAsync(102, f => f.U32(11) == connector.Handle, what: "the connector refused")).I32(15)
            .Should().Be((int)ResultCode.NotActable);
        attacker.Mark();
        (await attacker.LineAsync("@RAID", "SIEGE_STATUS|", TimeSpan.FromSeconds(15))).Should().Be("SIEGE_STATUS|100|100|0|");

        // A fallen defender comes back at its own door, still in the siege.
        await defender.WarpAsync(221_100, 124_600);
        await ReviveAsync(defender);
        (MathF.Abs(defender.X - 220_899) < 60 && MathF.Abs(defender.Y - 124_909) < 60 && defender.Layer == 1).Should().BeTrue(defender.Describe());

        // The posts are the defender's until somebody beats their guardian and spends fifteen seconds at their stone.
        await defender.WarpAsync(224_000, 124_050);
        await UsePostAsync(defender, SecondPost);
        (await defender.CastErrorAsync(TakePost)).Should().Be(ResultCode.NotActable, "the post is already its side's");
        await attacker.WarpAsync(219_210, 121_660);
        await UsePostAsync(attacker, FirstPost);
        (await attacker.CastErrorAsync(TakePost)).Should().Be(ResultCode.NotActable, "its guardian stands");
        await attacker.SlayAsync(await SeeAsync(attacker, PostGuardian));
        Player.MarkAll(players);
        await UsePostAsync(attacker, FirstPost);
        (await attacker.CastErrorAsync(TakePost)).Should().Be(ResultCode.Success);
        await defender.LineAsync("@NOTICE", $"@692\v#@guild_name@#\v{attack}\v", TimeSpan.FromSeconds(20));
        await SeeAsync(attacker, PostGuardian);
        await ReviveAsync(attacker);
        (MathF.Abs(attacker.X - 219_197) < 60 && MathF.Abs(attacker.Y - 121_672) < 60 && attacker.Layer == 1).Should().BeTrue(attacker.Describe());

        // The core cannot be hurt while its guardian lives.
        await attacker.WarpAsync(220_815, 123_560);
        var guarded = await SeeAsync(attacker, Core);
        attacker.Mark();
        await attacker.AttackAsync(guarded.Handle);
        (await attacker.ExpectAsync(102, f => f.U32(11) == guarded.Handle, what: "the guarded core refused")).I32(15)
            .Should().Be((int)ResultCode.NotActable);
        Player.MarkAll(players);
        await SlayCoreAsync(attacker, CoreGuardian, (220_740, 123_480));
        await attacker.UntilAsync(() => OwnerOf(Places.SiegeDungeon) == GuildOf(attacker), "the core changes hands");
        // Both sides are sent to their new doors.
        await defender.LineAsync("@NOTICE", $"@694\v#@guild_name@#\v{attack}\v");
        await attacker.UntilAsync(() => MathF.Abs(attacker.Y - 124_909) < 60, "the attacker now defends");
        await defender.UntilAsync(() => MathF.Abs(defender.Y - 120_883) < 60, "the defender now attacks");
        await attacker.WarpAsync(222_667, 121_100);
        Player.MarkAll(players);
        await attacker.SlayAsync(await SeeAsync(attacker, Connector));

        await attacker.LineAsync("@RAID", $"SIEGE_RESULT|SUCC|ATK|{Places.SiegeDungeon}|{attack}|");
        await defender.LineAsync("@RAID", $"SIEGE_RESULT|FAIL|DEF|{Places.SiegeDungeon}|{attack}|");
        await defender.LineAsync("@RAID", "SIEGE_END|");
        await attacker.UntilAsync(() => attacker.Layer == 0, "the way back", TimeSpan.FromSeconds(10));
        await using var db = GameWorld.Telecaster();
        db.Dungeons.Single(d => d.Id == Places.SiegeDungeon).OwnerGuildId.Should().Be(GuildOf(attacker));
        db.Guilds.Single(g => g.Name == defence).DungeonId.Should().BeNull();
        // The loser registers nowhere for a while.
        await RefusedAsync(defender, $"/graid {Places.RaidDungeon}");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task An_ownerless_dungeon_is_taken_taxed_and_given_up()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Founder with { At = (7450, 7722) });
        var (owner, visitor) = (players[0], players[1]);
        var guild = await GuildTests.FoundAsync(owner);
        await GuildTests.JoinAsync(owner, visitor);
        foreach (var player in players) await player.CommandAsync("/level 120");
        await GrantAsync(Places.EmptyDungeon, EmptyPortal, EmptyDoor, owner, guild, null);
        await RefusedAsync(owner, "/gtax 5");

        await JoinSiegeAsync(owner, EmptyPortal, EmptyDoor);
        await SlayCoreAsync(owner, EmptyGuardian, (220_740, 75_096));
        await owner.LineAsync("@RAID", $"SIEGE_RESULT|SUCC|ATK|{Places.EmptyDungeon}|{guild}|");
        await owner.UntilAsync(() => owner.Layer == 0, "the way back", TimeSpan.FromSeconds(10));

        // The tax: bounded, the manager's alone, and paid once.
        await RefusedAsync(owner, "/gtax 11");
        await RefusedAsync(owner, "/gtax 0");
        await RefusedAsync(visitor, "/gtax 5");
        owner.Say("/gtax 7");
        await owner.SettleAsync();
        await using (var db = GameWorld.Telecaster())
        {
            db.Dungeons.Single(d => d.Id == Places.EmptyDungeon).TaxRate.Should().Be(7);
            var held = db.Guilds.Single(g => g.Name == guild);
            (held.Gold, held.Chaos) = (12_345, 50);
            db.SaveChanges();
        }

        await RefusedAsync(visitor, "/gwithdraw gold");
        var before = owner.Gold;
        owner.Mark();
        for (var i = 0; i < 10; i++) owner.Say("/gwithdraw gold");
        // All ten answered: one still waiting would take the tax written below.
        await owner.UntilAsync(() => owner.Received(Frames.Chat).Count(line => Frames.ChatOf(line) is { Sender: "@GUILD" } chat
            && chat.Message.StartsWith("ERROR_INVALID_COMMAND", StringComparison.Ordinal)) == 9, "nine refusals");
        await owner.UntilAsync(() => owner.Gold == before + 12_345, "the tax");
        owner.Gold.Should().Be(before + 12_345);

        // The same through the dungeon's manager.
        await using (var db = GameWorld.Telecaster())
        {
            db.Guilds.Single(g => g.Name == guild).Gold = 1_000;
            db.SaveChanges();
        }

        // The manager stands inside, at the door of the public dungeon.
        await owner.WarpAsync(222860, 72420);
        var page = await ManagerAsync(owner);
        page.Offers($"management_menu( {Places.EmptyDungeon} )").Should().BeTrue();
        (await ManagerAsync(visitor, true)).Offers($"management_menu( {Places.EmptyDungeon} )").Should().BeFalse("a plain member manages nothing");
        page = await owner.ChooseForPageAsync($"management_menu( {Places.EmptyDungeon} )");
        page.Text.Should().Contain("1000");
        await owner.ChooseForPageAsync($"tax_collection( {Places.EmptyDungeon} )");
        owner.Choose($"tax_collection_click( {Places.EmptyDungeon} )");
        await owner.UntilAsync(() => owner.Gold == before + 13_345, "the tax of the manager");

        await RefusedAsync(visitor, "/gdropdungeon");
        await ManagerAsync(owner);
        await owner.ChooseForPageAsync($"dungeon_drop( {Places.EmptyDungeon} )");
        owner.Choose($"click_dungeon_drop( {Places.EmptyDungeon} )");
        await owner.UntilAsync(() => OwnerOf(Places.EmptyDungeon) is null, "the dungeon nobody holds");
        await RefusedAsync(owner, "/gwithdraw gold");
    }

    /// <summary>What a raid week leaves behind: the winner and the guild that holds the dungeon.</summary>
    private static async Task GrantAsync(int dungeon, int portal, (int X, int Y) door, Player attacker, string attack, string? defence)
    {
        await using (var db = GameWorld.Telecaster())
        {
            var attacking = db.Guilds.Single(g => g.Name == attack);
            var defending = defence is null ? null : db.Guilds.Single(g => g.Name == defence);
            attacking.DungeonId = dungeon;
            if (defending is not null) defending.DungeonId = dungeon;
            db.Dungeons.Add(new DungeonEntity { Id = dungeon, TaxRate = 1, OwnerGuildId = defending?.Id, RaidGuildId = attacking.Id });
            await db.SaveChangesAsync();
        }

        // Without an attack team the portal leads to the public dungeon, siege or not.
        await attacker.WarpAsync(door.X, door.Y);
        await DungeonTests.UseAsync(attacker, portal);
        await attacker.ExpectAsync(12, what: "the public dungeon");
        await attacker.SettleAsync();
        attacker.Layer.Should().Be(0);
    }

    private static async Task JoinSiegeAsync(Player player, int portal, (int X, int Y) door)
    {
        player.Mark();
        player.Say($"/rpcreate Siege{player.Handle}");
        await player.LineAsync("@PARTY", "PINFO|");
        await player.WarpAsync(door.X, door.Y);
        await DungeonTests.UseAsync(player, portal);
        await player.ExpectAsync(12, what: "the siege");
        await player.SettleAsync();
        player.Layer.Should().Be(1);
    }

    /// <summary>The guardian first, from where the core is out of view: the GM command fells everything it sees.</summary>
    private static async Task SlayCoreAsync(Player player, int guardian, (int X, int Y) at)
    {
        await player.WarpAsync(at.X - 270, at.Y - 396);
        await player.SlayAsync(await SeeAsync(player, guardian));
        await player.WarpAsync(at.X + 75, at.Y + 80);
        player.Mark();
        await player.SlayAsync(await SeeAsync(player, Core));
    }

    private static async Task UsePostAsync(Player player, int post)
    {
        Seen? Find() => player.World.Values.FirstOrDefault(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == post);
        await player.UntilAsync(() => Find() is not null, $"the post {post}");
        player.Mark();
        player.Cast(TakePost, Find()!.Handle);
    }

    private static async Task ReviveAsync(Player player)
    {
        player.Mark();
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");
        player.Mark();
        player.Send(513, player.Handle, (sbyte)0);
        await player.ExpectAsync(12, what: "the way back into the fight");
        await player.ExpectResultAsync(513);
        await player.SettleAsync();
    }

    private static async Task AllyAsync(Player leader, string name)
    {
        await leader.CommandAsync("/level 60");
        await leader.TalkAsync(1012);
        await leader.ChooseForPageAsync("guild_alliance()");
        leader.Choose("show_alliance_create()");
        await leader.ExpectAsync(660, what: "the window that asks the name of the alliance");
        leader.Mark();
        leader.Say($"/gacreate {name}");
        await leader.ExpectAsync(3000, what: "the page that confirms the name");
        leader.Mark();
        leader.Choose($"createalliance( '{name}' )");
        await leader.LineAsync("@GUILD", "AINFO|");
    }

    private static async Task<Dialog> ManagerAsync(Player player, bool warp = false)
    {
        if (warp) await player.WarpAsync(222860, 72420);
        return await player.TalkAsync(4088);
    }

    /// <summary>A boss stands somewhere in its spawn area, about two views wide: looks from the middle of each quarter.</summary>
    private static async Task SlayBossAsync(Player player, int boss, (int X, int Y) corner)
    {
        for (var i = 0; i < 4 && player.Monsters.All(m => Player.ResourceOf(m) != boss); i++)
        {
            await player.WarpAsync(corner.X + 270 + i % 2 * 520, corner.Y + 270 + i / 2 * 520);
            await player.SettleAsync();
        }

        await player.SlayAsync(await SeeAsync(player, boss));
    }

    private static async Task<Seen> SeeAsync(Player player, int monster)
    {
        Seen? Find() => player.Monsters.FirstOrDefault(m => Player.ResourceOf(m) == monster && !player.IsDead(m.Handle));
        await player.UntilAsync(() => Find() is not null, $"the monster {monster}");
        return Find()!;
    }

    private static async Task RefusedAsync(Player player, string command)
    {
        player.Mark();
        player.Say(command);
        await player.LineAsync("@GUILD", "ERROR_INVALID_COMMAND");
    }

    private static async Task TeamRefusedAsync(Player player, string command, string code)
    {
        player.Mark();
        player.Say(command);
        await player.LineAsync("@RAID", code);
    }

    private static long? OwnerOf(int dungeon)
    {
        using var db = GameWorld.Telecaster();
        return db.Dungeons.Single(d => d.Id == dungeon).OwnerGuildId;
    }

    private static long? GuildOf(Player player)
    {
        using var db = GameWorld.Telecaster();
        return db.Characters.Single(c => c.Id == player.Id).GuildId;
    }
}
