namespace Navislamia.E2ETests.Scenarios;

/// <summary>The jobs after the first one: the second job, the master class, its reset, and the change of race.</summary>
public sealed class JobTests : Scenario
{
    private const int JobNpc = 1004, MasterNpc = 11555, MasterQuest = 3322, RaceStone = 601100284, TalentSkill = 21102;
    private static readonly (int, int) Mentor = (8964, 8112), Master = (30656, 41505);

    [Test]
    public async Task The_second_job_then_the_master_class_are_reached_at_their_npcs()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Mentor });
        await BecomeAsync(player, 201);

        await player.CommandAsync("/level 50");
        await player.CommandAsync("/joblevel 39");
        (await JobsAsync(player)).Should().BeEmpty("job level 40 first");
        await player.CommandAsync("/joblevel 40");
        await ChangeAsync(player, 210);
        player.Properties["job_level"].Should().Be(1);
        player.Properties["job_1"].Should().Be(201);
        player.Properties["jlv_1"].Should().Be(40);

        await player.CommandAsync("/level 147");
        await player.CommandAsync("/joblevel 49");
        await player.WarpAsync(Master.Item1, Master.Item2);
        (await player.TalkAsync(MasterNpc)).Menu.Should().NotContain(m => m.Trigger.StartsWith("Run_JobChange"), "the trial first");
        await using (var database = GameWorld.Telecaster())
        {
            database.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity
                { CharacterId = player.Id, Code = MasterQuest, CompletedAt = DateTime.UtcNow });
            await database.SaveChangesAsync();
        }

        player.Mark();
        var page = await player.TalkAsync(MasterNpc);
        await ConfirmAsync(player, page, 220);
        await player.UntilAsync(() => player.Properties["tp"] == 2, "the talent points of the master class");

        // A talent skill is paid with them.
        var jp = player.Jp;
        (await player.AskAsync(402, player.Handle, TalentSkill, (ushort)1)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties["tp"] == 1, "a talent point less");
        player.Jp.Should().Be(jp);

        await player.ReconnectAsync();
        (player.Properties["job"], player.Properties["job_level"], player.Properties["tp"]).Should().Be((220, 1, 1));
        SkillTests.LevelOf(player, TalentSkill).Should().Be(1);
    }

    [Test]
    public async Task A_master_takes_its_talents_back_for_gold_or_for_points()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Mentor, Gold = 9_999 });
        await player.CommandAsync("/level 150");
        await player.CommandAsync("/job 220");
        await player.UntilAsync(() => player.Properties.GetValueOrDefault("tp") == 2, "the master class");
        (await player.AskAsync(402, player.Handle, TalentSkill, (ushort)1)).Should().Be(ResultCode.Success);

        // One rupee is missing: nothing is taken.
        await ResetAsync(player, "gold_skill_reset_check(npc_id)");
        await player.SettleAsync();
        (player.Gold, player.Properties["tp"]).Should().Be((9_999, 1));

        await player.CommandAsync("/gold 1");
        player.Mark();
        await ResetAsync(player, "gold_skill_reset_check(npc_id)");
        await player.UntilAsync(() => player.Gold == 0 && player.Properties["tp"] == 2, "the points back and the price paid");
        (await player.ExpectAsync(403, f => f.U8(13) == 1, what: "the skill window emptied")).U32(7).Should().Be(player.Handle);

        // The second reset costs more, in job points this time; the first price no longer does.
        (await player.AskAsync(402, player.Handle, TalentSkill, (ushort)1)).Should().Be(ResultCode.Success);
        await player.CommandAsync("/jp 2000");
        var jp = player.Jp;
        await ResetAsync(player, "jp_skill_reset_check(npc_id)");
        await player.SettleAsync();
        (player.Jp, player.Properties["tp"]).Should().Be((jp, 1));
        await player.CommandAsync("/jp 500000");
        jp = player.Jp;
        await ResetAsync(player, "jp_skill_reset_check(npc_id)");
        await player.UntilAsync(() => player.Properties["tp"] == 2, "the point back");
        player.Jp.Should().Be(jp - 500_000);

        await player.ReconnectAsync();
        (player.Gold, player.Jp, player.Properties["tp"]).Should().Be((0, jp - 500_000, 2));
        SkillTests.LevelOf(player, TalentSkill).Should().Be(0);
    }

    [Test]
    public async Task A_stone_changes_the_race_and_only_a_stone()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Mentor }, new Setup { At = Mentor });
        var (player, witness) = (players[0], players[1]);
        await player.CommandAsync("/level 20");
        await player.CommandAsync("/joblevel 10");
        await BecomeAsync(player, 202);

        await player.TalkAsync(JobNpc);
        (await player.ChooseForPageAsync("NPC_JobChange_change_race()")).Menu
            .Should().NotContain(m => m.Trigger.StartsWith("NPC_JobChange_set_race"), "no stone");
        // The page never offered it.
        player.Mark();
        player.Choose("NPC_JobChange_set_race(5)");
        await player.SettleAsync();
        player.Properties["job"].Should().Be(202);

        await player.CommandAsync($"/item {RaceStone} 1");
        await player.TalkAsync(JobNpc);
        var page = await player.ChooseForPageAsync("NPC_JobChange_change_race()");
        page.Menu.Select(m => m.Trigger).Where(t => t.Contains("set_race")).Should()
            .BeEquivalentTo("NPC_JobChange_set_race(5)", "NPC_JobChange_set_race(3)");
        await player.ChooseForPageAsync("NPC_JobChange_set_race(5)");
        await player.UntilAsync(() => player.Properties["job"] == 300 && player.CountOf(RaceStone) == 0, "the base job of the Asura");

        await using (var database = GameWorld.Telecaster())
            (await database.Characters.FindAsync((long)player.Id))!.Race.Should().Be((int)Race.Asura);
        await player.ReconnectAsync();
        player.Properties["job"].Should().Be(300);
        // Seen by the others under the new race.
        await witness.UntilAsync(() => witness.Sees(player), "the player again");
        await BecomeAsync(player, 301);
    }

    /// <summary>
    /// The first level is paid back by the reset: the second one, asked for while the database writes, must not be learned
    /// on top of it for the price of one.
    /// </summary>
    [Test]
    public async Task A_skill_asked_for_during_a_reset_is_not_kept()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Mentor });
        await player.CommandAsync("/level 150");
        await player.CommandAsync("/job 220");
        await player.CommandAsync("/jp 2000");
        await player.UntilAsync(() => player.Properties.GetValueOrDefault("tp") == 2, "the master class");
        (await player.AskAsync(402, player.Handle, TalentSkill, (ushort)1)).Should().Be(ResultCode.Success);

        const string reset = "jp_skill_reset_check(npc_id)";
        await player.TalkAsync(JobNpc);
        await player.ChooseForPageAsync("NPC_JobChange_change_job()");
        var said = BitConverter.GetBytes((ushort)reset.Length).Concat(System.Text.Encoding.ASCII.GetBytes(reset)).ToArray();
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(402, player.Handle, TalentSkill, (ushort)2), 6)
            .Prepend(Wire.Frame(3001, said)));

        await player.UntilAsync(() => player.Properties["tp"] == 2, "both points back");
        await player.ReconnectAsync();
        (SkillTests.LevelOf(player, TalentSkill), player.Properties["tp"]).Should().Be((0, 2));
    }

    [Test]
    public async Task What_the_new_job_may_not_wear_goes_back_to_the_bag()
    {
        const int fighterArmor = 3000861;
        var player = await EnterAsync(new Setup { Admin = true, At = Mentor, Items = new[] { (fighterArmor, 1L) } });
        await player.CommandAsync("/level 20");
        await player.CommandAsync("/job 201");
        (await player.EquipAsync(player.Item(fighterArmor), 2)).Should().Be(ResultCode.Success);

        player.Mark();
        await player.CommandAsync("/job 202");
        (await player.ExpectAsync(287, f => f.U32(7) == player.Item(fighterArmor).Handle, what: "the armour taken off"))
            .I16(11).Should().Be(-1);
        (await player.EquipAsync(player.Item(fighterArmor), 2)).Should().Be(ResultCode.NotActable);

        await player.DisconnectAsync();
        var saved = await Saved.OfAsync(player);
        saved.Worn.Should().NotContain(fighterArmor);
        saved.InBag(fighterArmor).Should().Be(1);
    }

    private static async Task ResetAsync(Player player, string trigger)
    {
        await player.TalkAsync(JobNpc);
        await player.ChooseForPageAsync("NPC_JobChange_change_job()");
        await player.ChooseForPageAsync(trigger);
    }

    private static async Task<string[]> JobsAsync(Player player)
    {
        await player.TalkAsync(JobNpc);
        return (await player.ChooseForPageAsync("NPC_JobChange_change_job()")).Menu.Select(m => m.Trigger)
            .Where(t => t.StartsWith("Run_JobChange")).ToArray();
    }

    private static async Task BecomeAsync(Player player, int job)
    {
        if (player.Level < 10) await player.CommandAsync("/level 10");
        await player.CommandAsync("/joblevel 10");
        await ChangeAsync(player, job);
    }

    private static async Task ChangeAsync(Player player, int job)
    {
        await player.TalkAsync(JobNpc);
        await ConfirmAsync(player, await player.ChooseForPageAsync("NPC_JobChange_change_job()"), job);
    }

    /// <summary>The job on the page, the "are you sure" page, then the change.</summary>
    private static async Task ConfirmAsync(Player player, Dialog page, int job)
    {
        var sure = await player.ChooseForPageAsync(page.Menu.Single(m => m.Trigger.Contains($", {job} )")).Trigger);
        int Changes() => player.EverythingLines("@SCRIPT").Count(l => l.Contains("@90010017"));
        var before = Changes();
        player.Choose(sure.Menu.First(m => m.Trigger.StartsWith("Run_JobChange_common(")).Trigger);
        await player.UntilAsync(() => player.Properties["job"] == job, $"the job {job}");
        // The line comes last: another change asked before it is refused, this one is not over.
        await player.UntilAsync(() => Changes() > before, "the end of the change");
    }
}
