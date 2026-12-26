using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The props that are neither a portal nor a dungeon's door: the altar, a dungeon's stone, what is gathered.</summary>
public sealed class PropTests : Scenario
{
    private const int Altar = 9000, RaidStone = 130693, SecretExit = 70192, Crystals = 30001, JudgedGate = 130881, QuestGate = 130883, LayerGate = 121052;
    private const int Gather = 6901, UseProp = 6904, CrystalQuest = 1019, Crystal = 1000003;

    [Test]
    public async Task The_altar_opens_its_window_and_takes_gold_talent_and_things()
    {
        const int potion = 602001;
        var player = await EnterAsync(new Setup
        {
            At = (7396, 6660), Gold = 20_000_000, Items = new[] { (potion, 10L) }, Character = c => c.Jp = 50_000
        });
        await DungeonTests.UseAsync(player, Altar);
        var window = Dialog.Read(await player.ExpectAsync(3000, what: "the donation window"));
        (window.Type, window.Title).Should().Be((2, "DONATION"));

        var pile = player.Item(potion);
        player.Mark();
        (await player.AskAsync(258, 10_000_000L, 20_000, (byte)1, pile.Handle, 4L)).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        (player.Gold, player.Jp, player.CountOf(potion)).Should().Be((10_000_000, 30_000, 6));
        player.Properties["immoral"].Should().BeLessThanOrEqualTo(-1_000 * 10_000, "a gift of ten million is a thousand moral points");

        await player.DisconnectAsync();
        var saved = await Saved.OfAsync(player);
        (saved.Gold, saved.Jp, saved.InBag(potion)).Should().Be((10_000_000, 30_000, 6));
    }

    [Test]
    public async Task The_best_donor_of_the_month_takes_its_wings_at_the_altar()
    {
        const int wings = 3630024;
        var player = await EnterAsync(new Setup { At = (7396, 6660) });
        await player.DisconnectAsync();
        var month = DateTime.Now.AddDays(1 - DateTime.Now.Day).AddMonths(-1);
        await using (var database = GameWorld.Telecaster())
        {
            database.DonationScores.Add(new DonationScoreEntity
                { CharacterId = player.Id, Period = month.Year * 100 + month.Month, Score = 900_000_000m });
            await database.SaveChangesAsync();
        }

        await player.ReconnectAsync();
        await player.UntilAsync(() => player.Everything(22).Any(f => System.Text.Encoding.ASCII.GetString(f).Contains("@6748")), "the notice");
        await DungeonTests.UseAsync(player, Altar);
        await player.ExpectAsync(3000, f => Dialog.Read(f).Title == "DONATION_REWARD", what: "the reward");
        await player.UntilAsync(() => player.CountOf(wings) == 1, "the wings");

        await DungeonTests.UseAsync(player, Altar);
        await player.ExpectAsync(3000, f => Dialog.Read(f).Title == "DONATION", what: "the ordinary window");
        await player.SettleAsync();
        player.CountOf(wings).Should().Be(1);
        await using (var database = GameWorld.Telecaster())
        {
            var saved = await database.Items.AsNoTracking().SingleAsync(i => i.CharacterId == player.Id && i.ItemResourceId == wings);
            saved.ExpiresAt!.Value.ToLocalTime().Should().Be(new DateTime(month.Year, month.Month, 1).AddMonths(2));
        }
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_raid_is_registered_and_cancelled_at_the_dungeons_stone()
    {
        var players = await EnterAsync(GuildTests.Founder, GuildTests.Beside with { Admin = true });
        var (leader, member) = (players[0], players[1]);
        var guild = await GuildTests.FoundAsync(leader);
        await GuildTests.JoinAsync(leader, member);
        foreach (var player in players)
        {
            // The monsters around the stone kill a beginner.
            await player.CommandAsync("/immortal on");
            await player.WarpAsync(152160, 102900);
        }

        var register = $"request_dungeon_raid( {Places.RaidDungeon} )";
        var page = await StoneAsync(leader);
        page.Type.Should().Be(1);
        page.Title.Should().StartWith($"{Places.RaidDungeon}|").And.Contain("|1|", "the raids are open");
        page.Offers(register).Should().BeFalse("the dungeon is not for this level");
        await leader.CommandAsync("/level 120");
        (await StoneAsync(member)).Offers(register).Should().BeFalse("a plain member registers nothing");

        (await StoneAsync(leader)).Offers(register).Should().BeTrue();
        leader.Mark();
        leader.Choose(register);
        await leader.LineAsync("@GUILD", $"RAID_REGISTER|{Places.RaidDungeon}|");
        page = await StoneAsync(leader);
        page.Offers(register).Should().BeFalse();
        page.Text.Should().Contain($"{guild}|{leader.Name}|");

        // With an attack team, the cancellation asks first and takes the team with it.
        leader.Say("/rpcreate Pierre");
        await leader.LineAsync("@PARTY", "PINFO|");
        await StoneAsync(leader);
        leader.Mark();
        leader.Choose("request_dungeon_raid( 0 )");
        await DungeonTests.ConfirmAsync(leader);
        await leader.LineAsync("@RAID", "RAID_CANCEL|");
        (await StoneAsync(leader)).Offers(register).Should().BeTrue("the week is still open");

        // A button that was not shown is not pressed.
        member.Mark();
        await StoneAsync(member);
        member.Choose(register);
        await member.ExpectNothingAsync(22, f => LoadTest.Frames.ChatOf(f).Message.StartsWith("RAID_REGISTER"), what: "a registration");
        await using var db = GameWorld.Telecaster();
        db.Guilds.Single(g => g.Name == guild).DungeonId.Should().BeNull();
    }

    [Test]
    public async Task The_way_out_of_a_secret_dungeon_leads_to_the_return_point()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (121890, 24400) });
        player.Mark();
        await DungeonTests.UseAsync(player, SecretExit);
        var home = await player.ExpectAsync(12, what: "the return point");
        await player.WarpAsync(121890, 24400);
        player.Mark();
        player.Say("/home");
        var command = await player.ExpectAsync(12, what: "home");
        home.F32(7).Should().BeApproximately(command.F32(7), 60);
        home.F32(11).Should().BeApproximately(command.F32(11), 60);
    }

    [Test]
    public async Task What_a_quest_gathers_is_picked_by_its_quest_alone_one_at_a_time_and_grows_back()
    {
        var players = await EnterAsync(Gatherer(1), Gatherer(1), Gatherer(null));
        var (first, second, passerBy) = (players[0], players[1], players[2]);
        foreach (var player in players) await player.CommandAsync("/immortal");
        Seen Vein(Player player) => player.World.Values.Where(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == Crystals)
            .MinBy(o => MathF.Abs(o.X - 175079) + MathF.Abs(o.Y - 51600))!;
        foreach (var player in players)
            await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == Crystals), "the crystals",
                TimeSpan.FromSeconds(20)); // a prop with a regeneration time first stands that long after the start (15 s)
        var veins = players.Select(Vein).ToArray();

        passerBy.Mark();
        passerBy.Cast(Gather, veins[2].Handle);
        (await passerBy.CastErrorAsync(Gather)).Should().Be(ResultCode.NotActable, "nobody asked for it");

        Player.MarkAll(players);
        first.Cast(Gather, veins[0].Handle);
        (await first.CastErrorAsync(Gather)).Should().Be(ResultCode.Success);
        second.Cast(Gather, veins[1].Handle);
        (await second.CastErrorAsync(Gather)).Should().NotBe(ResultCode.Success, "somebody is already at it");
        await first.UntilAsync(() => first.CountOf(Crystal) == 1, "the crystal");
        await second.UntilAsync(() => !second.World.ContainsKey(veins[1].Handle), "the vein is spent");
        second.CountOf(Crystal).Should().Be(0);

        second.Mark();
        second.Cast(Gather, veins[1].Handle);
        await second.ExpectNothingAsync(401, f => f.U32(10) == second.Handle && f.U8(31) == 0, during: TimeSpan.FromSeconds(4), what: "a second harvest");
        second.CountOf(Crystal).Should().Be(0);
        await second.UntilAsync(() => second.World.Values.Any(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == Crystals
                                                               && MathF.Abs(o.X - veins[1].X) < 1 && MathF.Abs(o.Y - veins[1].Y) < 1),
            "the vein grows back", TimeSpan.FromSeconds(25));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_judged_gate_opens_for_its_crystals_and_its_quest()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (174790, 63050), Items = new[] { (1000075, 1L) }, Character = c =>
            c.Quests = new List<CharacterQuestEntity> { new() { Code = 1247, StartId = 1, Progress = 1, Value = new int[6], Status = new int[6] } } });
        await player.CommandAsync("/immortal");

        await DungeonTests.UseAsync(player, JudgedGate);
        (await player.CastErrorAsync(UseProp)).Should().Be(ResultCode.NotActable, "the first crystal is missing");
        await player.CommandAsync("/item 1000076 1");
        await DungeonTests.UseAsync(player, JudgedGate);
        await player.LineAsync("@SCRIPT", "@1233");
        await player.CommandAsync("/item 1000077 1");
        await DungeonTests.UseAsync(player, JudgedGate);
        var warp = await player.ExpectAsync(12, what: "behind the gate");
        warp.F32(7).Should().BeInRange(190072, 190083);
        warp.F32(11).Should().BeInRange(34171, 34182);

        await player.WarpAsync(190405, 36260);
        await DungeonTests.UseAsync(player, QuestGate);
        await player.LineAsync("@SCRIPT", "@1233");
        player.Received(12).Should().BeEmpty("the quest is not done");

        await player.WarpAsync(200092, 168560);
        await DungeonTests.UseAsync(player, LayerGate);
        (await player.ExpectAsync(12, what: "the other side")).F32(7).Should().BeApproximately(88817, 20);
    }

    private static async Task<Dialog> StoneAsync(Player player)
    {
        await DungeonTests.UseAsync(player, RaidStone);
        return Dialog.Read(await player.ExpectAsync(3000, what: "the stone of the dungeon"));
    }

    private static Setup Gatherer(int? progress) => new()
    {
        Admin = true, At = (175090, 51640),
        Character = c =>
        {
            if (progress is { } value)
                c.Quests = new List<CharacterQuestEntity>
                    { new() { Code = CrystalQuest, StartId = 1, Progress = (byte)value, Value = new int[6], Status = new int[6] } };
        }
    };
}
