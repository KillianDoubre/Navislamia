using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// The first quests of the Island of Trainees, from the offer to the reward. One after the other: they all hunt the ground
/// of the same trainer.
/// </summary>
[Parallelizable(ParallelScope.Self)]
public sealed class QuestTests : Scenario
{
    private const int Trainer = 3011, Hunt = 1005;

    [Test]
    public async Task The_first_hunting_quest_is_taken_followed_and_rewarded()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (165220, 52420) });
        await TakeAsync(player, Hunt);

        await HuntAsync(player, player, 3);

        await player.WarpAsync(165220, 52420);
        var exp = player.Exp;
        await FinishAsync(player, Hunt, option: 0);

        await player.UntilAsync(() => player.Exp == exp + 5 && player.CountOf(603001) > 0, "the reward");
        player.CountOf(106101).Should().BeGreaterThanOrEqualTo(1, "the weapon chosen");
        await player.UntilAsync(() => QuestEntry(player, Hunt) is null, "the quest to leave the list");
        (await player.TalkAsync(Trainer)).Offers($"quest_info({Hunt})").Should().BeFalse("it is not repeatable");
        await using var arcadia = GameWorld.Arcadia();
        var favor = await arcadia.QuestResources.Where(q => q.Id == Hunt).Select(q => q.Favor).SingleAsync();
        (await player.CommandAsync("/favor")).Should().Be(favor == 0 ? "No favor recorded." : $"Favor: {Trainer}={favor}");
    }

    /// <summary>"Find the altar": given by the keeper of the dungeon's sieges, reached where its lord stands.</summary>
    [Test]
    public async Task An_exploration_is_over_once_its_place_has_been_seen()
    {
        const int Exploration = 10186, Keeper = 4088;
        var player = await EnterAsync(new Setup { Admin = true, At = (222874, 72404), Character = c => c.Lv = 40 });
        player.Say("/immortal on");
        (await player.TalkAsync(Keeper)).Menu.Should().Contain(m => m.Label == "Dungeon Exploration: Relics of Arid Moonlight",
            "the client only has question marks for this title");
        await TakeAsync(player, Exploration, Keeper);
        await player.SettleAsync();
        (await player.TalkAsync(Keeper)).Menu.Should().NotContain(m => m.Trigger.Contains(Exploration.ToString()), "the altar has not been seen");

        player.Mark();
        await player.WarpAsync(220700, 75100);
        await player.ExpectAsync(601, f => f.I32(7) == Exploration && f.I32(11) == 1, what: "the altar seen");
        await player.WarpAsync(222874, 72404);
        await player.ReconnectAsync();
        var exp = player.Exp;
        await FinishAsync(player, Exploration, option: 0, npc: Keeper);
        await player.UntilAsync(() => player.Exp > exp && QuestEntry(player, Exploration) is null, "the reward");
    }

    [Test]
    public async Task A_quest_survives_a_reconnection_and_can_be_given_up()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (165220, 52420) });
        await TakeAsync(player, Hunt);
        await HuntAsync(player, player, 1);
        await player.SettleAsync();
        var counted = player.Everything(601).Last().I32(11);

        await player.ReconnectAsync();
        var entry = QuestEntry(player, Hunt);
        entry.Should().NotBeNull();
        entry!.Value.Should().Be(counted, "the kills before the reconnection");

        player.Send(603, Hunt);
        await player.ExpectAsync(600, f => f.U16(7) == 0, what: "the empty quest list");
        await player.WarpAsync(165220, 52420);
        (await player.TalkAsync(Trainer)).Menu.Should().Contain(m => m.Trigger.Contains(Hunt.ToString()), "it is offered again");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Ewan_offers_one_contract_at_a_time()
    {
        const int ewan = 4024;
        var player = await EnterAsync(new Setup { Admin = true, At = (152746, 76640) });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 40");
        async Task<string[]> ContractsAsync() => (await player.TalkAsync(ewan)).Menu.Select(m => m.Trigger)
            .Where(t => t.StartsWith("quest_info(94")).ToArray();

        var offered = await ContractsAsync();
        offered.Should().ContainSingle("his 24 contracts bear the same name").Which.Should().Be("quest_info(9406)", "the highest");
        await TakeAsync(player, 9406, ewan);
        await player.ExpectAsync(3000, what: "what NPC_Random_Quest_Start says");
        (await ContractsAsync()).Should().Equal(offered, "it runs: he has no other for now");
    }

    [Test]
    public async Task A_quest_cannot_be_finished_before_its_time_nor_twice()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (165220, 52420) });
        await TakeAsync(player, Hunt);

        player.Send(605, Hunt, (sbyte)0);
        await Task.Delay(700);

        (player.CountOf(603001), player.Exp).Should().Be((0, 0));
        (await QuestsAsync(player)).Should().Contain(Hunt);
    }

    [Test]
    public async Task A_reward_asked_many_times_at_once_is_given_once()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (165220, 52420) });
        await TakeAsync(player, Hunt);
        await HuntAsync(player, player, 3);
        await player.WarpAsync(165220, 52420);
        var exp = player.Exp;
        var offer = (await player.TalkAsync(Trainer)).Menu.First(m => m.Trigger.Contains(Hunt.ToString())).Trigger;
        (await player.ChooseForPageAsync(offer)).Type.Should().Be(8);

        await CheatEconomyTests.BurstAsync(player, Enumerable.Range(0, 8).Select(i => Wire.Frame(605, Hunt, (sbyte)(i % 2))));

        await player.ReconnectAsync();
        player.Exp.Should().Be(exp + 5);
        player.Bag.Values.Count(i => i.Code is 106101 or 103101 or 105101 && i.Wear < 0).Should().BeLessThanOrEqualTo(1);
        QuestEntry(player, Hunt).Should().BeNull();
    }

    [Test]
    public async Task The_kill_of_a_party_member_counts_for_the_quest()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (165220, 52420) }, new Setup { Admin = true, At = (165220, 52430) });
        await Player.FormPartyAsync(players[0], players[1]);
        await TakeAsync(players[1], Hunt);

        await HuntAsync(players[0], players[1], 1, together: true);
    }

    [Test]
    public async Task The_quest_giver_shows_its_mark()
    {
        var player = await EnterAsync(new Setup { At = (165220, 52420) });

        // To take: bit 8 of the NPC's status, as this player sees it.
        (player.Npc(Trainer).Enter.U32(26) & 0x700).Should().NotBe(0);
    }

    internal static async Task TakeAsync(Player player, int quest, int npc = Trainer)
    {
        var offer = await OfferAsync(player, quest, npc);
        var page = await player.ChooseForPageAsync(offer);
        var start = page.Menu.First(m => m.Trigger.StartsWith("start_quest")).Trigger;
        player.Choose(start);
        await player.ExpectAsync(600, f => Quests(f).Contains(quest), what: $"the quest {quest} in the list");
    }

    internal static async Task FinishAsync(Player player, int quest, int option, int npc = Trainer)
    {
        var offer = await OfferAsync(player, quest, npc);
        var page = await player.ChooseForPageAsync(offer);
        page.Type.Should().Be(8, "the reward window");
        (await player.AskAsync(605, quest, (sbyte)option)).Should().Be(ResultCode.Success);
    }

    /// <summary>The entry of this quest in the NPC's menu.</summary>
    private static async Task<string> OfferAsync(Player player, int quest, int npc)
    {
        var dialog = await player.TalkAsync(npc);
        return dialog.Menu.Select(m => m.Trigger).FirstOrDefault(trigger => trigger.Contains(quest.ToString()))
            ?? throw new AssertionException($"the NPC {npc} does not name the quest {quest}, only \"{dialog.Title}\": "
                + $"{string.Join(", ", dialog.Menu.Select(m => m.Trigger))}. {player.Describe()}");
    }

    /// <summary>
    /// Kills the quest's monsters, all those in view at once, until <paramref name="owner"/>'s quest window counts
    /// <paramref name="count"/> of them.
    /// </summary>
    private static async Task HuntAsync(Player hunter, Player owner, int count, bool together = false)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var target = await FindAsync(hunter, 1003);
            if (together) await owner.WarpAsync(target.X, target.Y);
            hunter.Say("/doit");
            for (var wait = 0; wait < 25; wait++)
            {
                if (owner.Everything(601).Any(f => f.I32(7) == Hunt && f.I32(11) >= count)) return;
                await Task.Delay(100);
            }
        }

        throw new AssertionException($"the kill {count} never reached the quest window. {owner.Describe()}");
    }

    /// <summary>A living monster of this resource, walking the ground around the trainer if none is in view.</summary>
    private static async Task<Seen> FindAsync(Player player, int code)
    {
        foreach (var (x, y) in new[] { (0f, 0f), (165290f, 53130f), (165100f, 51980f), (164260f, 51890f), (165400f, 52560f) })
        {
            if (x > 0) await player.WarpAsync(x, y);
            if (player.Monsters.Where(m => Player.ResourceOf(m) == code && !player.IsDead(m.Handle)).OrderBy(player.DistanceTo).FirstOrDefault() is { } found)
                return found;
        }

        throw new AssertionException($"no monster {code}. {player.Describe()}");
    }

    private static int[] Quests(byte[] f) => Enumerable.Range(0, f.U16(7)).Select(i => f.I32(11 + 61 * i)).ToArray();

    private static Task<int[]> QuestsAsync(Player player) => Task.FromResult(Quests(player.Everything(600).Last()));

    /// <summary>The first status of the quest in the last list.</summary>
    private static int? QuestEntry(Player player, int quest)
    {
        var list = player.Everything(600).Last();
        var at = Array.IndexOf(Quests(list), quest);
        return at < 0 ? null : list.I32(11 + 61 * at + 32);
    }
}
