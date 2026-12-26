namespace Navislamia.E2ETests.Scenarios;

/// <summary>Levels, jobs, rates, titles and staff roles.</summary>
public sealed class ProgressionTests : Scenario
{
    [Test]
    public async Task A_level_up_raises_the_stats_and_is_seen()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6900, 7500) }, new Setup { At = (6920, 7500) });
        await players[1].UntilAsync(() => players[1].Sees(players[0]), "the other");
        var before = players[0].Properties["max_hp"];
        Player.MarkAll(players);

        players[0].Say("/level 10");

        (await players[0].ExpectAsync(1002)).I32(11).Should().Be(10);
        await players[0].UntilAsync(() => players[0].Properties["max_hp"] > before && players[0].Hp == players[0].Properties["max_hp"], "full life");
        await players[1].ExpectAsync(1002, f => f.U32(7) == players[0].Handle, what: "the level of the other");
    }

    [Test]
    public async Task The_first_job_is_chosen_at_its_npc_and_kept()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (8964, 8112) });
        await player.CommandAsync("/level 9");
        var refused = await ChooseJobAsync(player);
        refused.Menu.Should().NotContain(m => m.Trigger.StartsWith("Run_JobChange"), "level 10 first");

        await player.CommandAsync("/level 10");
        await player.CommandAsync("/joblevel 10");
        var page = await ChooseJobAsync(player);
        var jobs = page.Menu.Where(m => m.Trigger.StartsWith("Run_JobChange")).ToArray();
        jobs.Should().HaveCount(3, "the three first jobs of the Deva");
        // The confirmation page, then the change itself.
        var confirm = await player.ChooseForPageAsync(jobs[0].Trigger);
        player.Choose(confirm.Menu.First(m => m.Trigger.StartsWith("Run_JobChange_common(")).Trigger);
        await player.UntilAsync(() => player.Properties["job"] is 201 or 202 or 203, "the new job");
        player.Properties["job_level"].Should().Be(1);

        var job = player.Properties["job"];
        await player.ReconnectAsync();
        player.Properties["job"].Should().Be(job);
        player.Properties["job_level"].Should().Be(1);
    }

    private static async Task<Dialog> ChooseJobAsync(Player player)
    {
        await player.TalkAsync(1004);
        return await player.ChooseForPageAsync("NPC_JobChange_change_job()");
    }

    [Test]
    public async Task A_title_is_granted_worn_and_kept()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync($"/granttitle {player.Name} 101");
        await player.CommandAsync("/titles");
        player.Mark();
        player.Say("/title 101");
        await player.ExpectAsync(1000, what: "the stats under the title");

        await player.ReconnectAsync();
        var worn = await player.CommandAsync("/titles");
        worn.Should().NotBeEmpty();
    }

    [Test]
    public async Task Secondary_titles_have_five_places_and_a_title_only_one()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        foreach (var title in new[] { 101, 102 }) await player.CommandAsync($"/granttitle {player.Name} {title}");
        // The announcement of a title follows the answer of the command.
        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.StartsWith("Title acquired: Title 102", StringComparison.Ordinal)), "the second title");

        (await player.CommandAsync("/subtitle 5 101")).Should().Contain("Secondary title 5");
        foreach (var wrong in new[] { "/subtitle 6 101", "/subtitle 0 101", "/subtitle 1 -4", "/subtitle 1" })
            (await player.CommandAsync(wrong)).Should().NotContain("Secondary title");
        (await player.CommandAsync("/subtitle 1 103")).Should().NotContain("Secondary title", "it is not owned");
        await player.ReconnectAsync();
        (await player.CommandAsync("/titles 101")).Should().NotBeEmpty();
        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.Contains("secondary", StringComparison.OrdinalIgnoreCase)), "the title kept in its place");
        (await player.CommandAsync("/subtitle 5 0")).Should().Contain("Secondary title 5");
    }

    [Test]
    public async Task An_admin_promotes_and_a_player_cannot()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup());
        await players[1].CommandAsync("/item 602001 5");
        players[1].CountOf(602001).Should().Be(0, "a player has no command");

        await players[0].CommandAsync($"/setrole {players[1].Name} gm");
        await players[1].SettleAsync();
        await players[1].CommandAsync("/item 602001 5");
        players[1].CountOf(602001).Should().Be(0, "items stay with the admins");
        var x = players[1].X;
        players[1].Say("/warp 7000 7000");
        await players[1].ExpectAsync(12, what: "the warp of a game master");
        x.Should().NotBe(7000);
    }

    [Test]
    public async Task The_character_info_of_every_race_enters_the_world()
    {
        var players = await EnterAsync(new Setup { Race = Race.Deva }, new Setup { Race = Race.Asura }, new Setup { Race = Race.Gaia });
        players.Select(p => p.Properties["job"]).Should().BeEquivalentTo(new long[] { 100, 200, 300 });
        players.Should().OnlyContain(p => p.Hp > 0 && p.Bag.Count > 0);
    }
}
