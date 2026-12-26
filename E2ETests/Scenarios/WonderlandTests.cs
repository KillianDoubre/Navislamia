using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Halloween Wonderland, open in this suite, and the channels its teleporters and the island's offer.</summary>
public sealed class WonderlandTests : Scenario
{
    private const int Gatekeeper = 9977, Inside = 9982, IslandTeleporter = 3005;

    /// <summary>The quest of the lost pumpkins of the towns, and the gatekeeper's, which follows it.</summary>
    private const int LostPumpkin = 1234, Candies = 1235;

    private static async Task FinishedAsync(Player player, params int[] quests)
    {
        await using var db = GameWorld.Telecaster();
        foreach (var quest in quests)
            db.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity { CharacterId = player.Id, Code = quest, CompletedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Only_who_finished_the_quest_of_the_gatekeeper_goes_in_and_the_way_out_leads_to_a_town()
    {
        var players = await EnterAsync(new Setup { At = (122972, 137780) }, new Setup { Admin = true, At = (122972, 137780) });
        var (stranger, guest) = (players[0], players[1]);
        await FinishedAsync(stranger, LostPumpkin);
        await FinishedAsync(guest, LostPumpkin, Candies);
        var refused = await stranger.TalkAsync(Gatekeeper);
        refused.Text.Should().Contain("90996706");
        refused.Offers($"quest_info({Candies})").Should().BeTrue("the candies he asks for");
        refused.Offers("RunTeleport_Wonderland()").Should().BeFalse();

        var open = await guest.TalkAsync(Gatekeeper);
        open.Offers("RunTeleport_Wonderland()").Should().BeTrue($"{open.Text}: {string.Join(", ", open.Menu)}");
        guest.Choose("RunTeleport_Wonderland()");
        await guest.UntilAsync(() => Math.Abs(guest.X - 180876) < 20 && Math.Abs(guest.Y - 13221) < 20, "Wonderland, for the first levels");
        await guest.CommandAsync("/immortal on");
        await guest.WarpAsync(181800, 12800);
        await guest.UntilAsync(() => guest.Monsters.Any(m => Player.ResourceOf(m) is 3011002 or 3012002 or 3013001), "its monsters");
        await guest.WarpAsync(180876, 13221);

        var way = await guest.TalkAsync(Inside);
        way.Offers("RunTeleport_Begin_TO_City( 0 , 172543 , 51447 )").Should().BeTrue();
        guest.Choose("RunTeleport_Begin_TO_City( 0 , 172543 , 51447 )");
        await guest.UntilAsync(() => Math.Abs(guest.X - 172543) < 120 && Math.Abs(guest.Y - 51447) < 120, "the island");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_island_teleporter_leads_to_no_channel_without_anybody_and_not_to_one_s_own()
    {
        var player = await EnterAsync(new Setup { At = (172132, 52010) });
        (await player.TalkAsync(IslandTeleporter)).Offers("Teleport_channel()").Should().BeTrue();
        var page = await player.ChooseForPageAsync("Teleport_channel()");
        page.Offers("show_channel_set()").Should().BeTrue();

        async Task<Dialog> AskAsync(int channel)
        {
            player.Mark();
            player.Choose("show_channel_set()");
            var window = await player.ExpectAsync(3003, what: "the number window");
            window.Ascii(13, window.U16(7)).Should().Be("number_input_window");
            return await player.ChooseForPageAsync($"on_channel_set({channel})");
        }

        (await AskAsync(9)).Text.Should().Contain("90300518", "nobody there");
        (await AskAsync(1)).Text.Should().Contain("90300519", "already there");
        player.Layer.Should().Be(0);
    }
}
