using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The NPC pages and quest scripts served from the official Lua (<c>npc_pages.json</c>, <c>quest_scripts.json</c>).</summary>
public sealed class NpcPageTests : Scenario
{
    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_healer_gives_the_hit_points_back_for_its_price()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (119706, 139880), Gold = 10_000 });
        await player.CommandAsync("/level 20");
        await player.CommandAsync("/immortal");
        var page = await player.TalkAsync(1088);
        page.Title.Should().Be("@90108801");
        var full = player.Hp;

        page = await player.ChooseForPageAsync("vie_healling()");
        page.Offers("pay_heal()").Should().BeTrue();
        await player.ChooseForPageAsync("pay_heal()");

        await player.UntilAsync(() => player.Gold < 10_000, "the price");
        player.Hp.Should().Be(full, "it was not hurt");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_grocer_of_the_lak_city_opens_its_shop()
    {
        var player = await EnterAsync(new Setup { At = (119666, 139870), Idle = true, Gold = 10_000 });
        var page = await player.TalkAsync(1089);

        player.Choose(page.Menu.Single(m => m.Trigger.StartsWith("open_market")).Trigger);

        (await player.ExpectAsync(250, what: "the shop")).U16(11).Should().BeGreaterThan(0);
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_camp_guide_does_not_offer_what_its_script_does_not()
    {
        // Monsters roam around the camps: the arrival protection stays on, or one may kill it before the dialog.
        var player = await EnterAsync(new Setup { At = (159657, 135255), Idle = true });

        var page = await player.TalkAsync(11002);

        page.Title.Should().Be("@90999106");
        page.Menu.Should().NotContain(m => m.Trigger.StartsWith("Binding"));
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_delivery_quest_gives_its_parcel_and_takes_it_at_the_other_end()
    {
        const int delivery = 1104, parcel = 1000022;
        var player = await EnterAsync(new Setup { Admin = true, At = (117516, 59480) });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 20");
        await CompletedAsync(player, 1103);

        await QuestTests.TakeAsync(player, delivery, 2003);
        await player.UntilAsync(() => player.CountOf(parcel) == 1, "the parcel");

        var (x, y) = await PlaceAsync(4003);
        await player.WarpAsync(x, y + 10);
        await QuestTests.FinishAsync(player, delivery, option: -1, npc: 4003);
        await player.UntilAsync(() => player.CountOf(parcel) == 0, "the parcel to be handed over");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task The_main_quest_goes_through_Juicy_and_the_quest_window()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (126596, 102540), Character = c => c.Sex = 2 });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 50");
        await CompletedAsync(player, 2000);
        (await player.TalkAsync(11202)).Offers("juicy_talkLink_1()").Should().BeTrue("she smells nothing yet");

        await player.CommandAsync("/buff 6007 1 600");
        var page = await player.TalkAsync(11202);
        foreach (var next in new[] { "juicy_talkLink_2()", "juicy_talkLink_2_1()", "juicy_talkLink_2_1_1()", "juicy_talkLink_2_1_1_1()" })
        {
            page.Offers(next).Should().BeTrue(next + " in " + string.Join(", ", page.Menu));
            page = await player.ChooseForPageAsync(next);
        }

        page.Text.Should().StartWith("QUEST|2001|");
        player.Choose(page.Menu.First(m => m.Trigger.StartsWith("start_quest")).Trigger);
        await player.ExpectAsync(600, f => f.U16(7) == 1 && f.I32(11) == 2001, what: "the quest in the list");
    }

    [Test]
    public async Task The_quest_window_shows_the_page_of_a_quest_in_progress_and_of_no_other()
    {
        var player = await EnterAsync(new Setup { At = (165220, 52420) });
        player.Send(604, 1005);
        await player.SettleAsync();
        player.Everything(3000).Should().BeEmpty("it was not taken");

        await QuestTests.TakeAsync(player, 1005);
        await player.SettleAsync();
        player.Mark();
        player.Send(604, 1005);

        var page = Dialog.Read(await player.ExpectAsync(3000, what: "the page of the quest"));
        page.Text.Should().StartWith("QUEST|1005|");
        page.Menu.Should().NotContain(m => m.Trigger.StartsWith("end_quest"), "nothing was hunted");
    }

    [Test]
    public async Task A_quest_of_no_NPC_is_handed_in_from_the_quest_window()
    {
        const int survey = 1260;
        var player = await EnterAsync();
        await using (var db = GameWorld.Telecaster())
        {
            var id = await db.Characters.Where(c => c.CharacterName == player.Name).Select(c => c.Id).SingleAsync();
            db.CharacterQuests.Add(new CharacterQuestEntity
                { CharacterId = id, Code = survey, StartId = 90999712, Progress = QuestRules.Finishable, Value = new int[6], Status = [3, 0, 0, 0, 0, 0] });
            await db.SaveChangesAsync();
        }

        await player.ReconnectAsync();
        player.Send(604, survey);
        var page = Dialog.Read(await player.ExpectAsync(3000, what: "the page of the quest"));
        (page.Type, page.Text).Should().Be((8, $"QUEST|{survey}|90999713"), "the reward window, with its own closing text");

        var gold = player.Gold;
        (await player.AskAsync(605, survey, (sbyte)0)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Gold == gold + 3_600 && player.CountOf(690303) > 0, "the reward");
    }

    /// <summary>Stone 30171 calls one of three creatures for quest 3352, and its death counts through its own script.</summary>
    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_creature_called_at_a_stone_counts_for_the_quest_by_its_death()
    {
        const int adventure = 3352, stone = 30171;
        var player = await EnterAsync(new Setup { Admin = true, At = (127987, 121790), Character = c => c.Lv = 150 });
        await player.CommandAsync("/immortal");
        await using (var db = GameWorld.Telecaster())
        {
            var id = await db.Characters.Where(c => c.CharacterName == player.Name).Select(c => c.Id).SingleAsync();
            db.CharacterQuests.Add(new CharacterQuestEntity { CharacterId = id, Code = adventure, StartId = 90604756,
                Progress = QuestRules.InProgress, RemainingSeconds = 550, Value = new int[6], Status = new int[6] });
            await db.SaveChangesAsync();
        }

        await player.ReconnectAsync();
        await player.CommandAsync("/immortal");
        await DungeonTests.UseAsync(player, stone);
        await player.UntilAsync(() => player.Monsters.Any(m => Player.ResourceOf(m) is >= 110011 and <= 110013), "the creature");

        player.Mark();
        await player.SlayAsync(player.Monsters.First(m => Player.ResourceOf(m) is >= 110011 and <= 110013));

        await player.ExpectAsync(601, f => f.I32(7) == adventure, what: "the quest's progress");
        await using var after = GameWorld.Telecaster();
        var quest = await after.CharacterQuests.SingleAsync(q => q.Code == adventure && q.Character.CharacterName == player.Name);
        (quest.Status[0], quest.Progress).Should().Be((1, QuestRules.Finishable));
    }

    private static async Task CompletedAsync(Player player, int quest)
    {
        await using var db = GameWorld.Telecaster();
        var id = await db.Characters.Where(c => c.CharacterName == player.Name).Select(c => c.Id).SingleAsync();
        db.Set<CharacterQuestCompletionEntity>().Add(new CharacterQuestCompletionEntity
            { CharacterId = id, Code = quest, CompletedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task<(float X, float Y)> PlaceAsync(int npc)
    {
        await using var db = GameWorld.Arcadia();
        var row = await db.NpcResources.Where(n => n.Id == npc).Select(n => new { n.X, n.Y }).SingleAsync();
        return ((float)row.X, (float)row.Y);
    }
}
