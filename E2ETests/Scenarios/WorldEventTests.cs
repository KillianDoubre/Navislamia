namespace Navislamia.E2ETests.Scenarios;

/// <summary>The events an operator runs. Alone: they reach everybody in the game.</summary>
[NonParallelizable]
public sealed class WorldEventTests : Scenario
{
    /// <summary>Strength Boost, and an item of no use to anybody.</summary>
    private const int Boost = 164401, Prize = 910000;

    private static Task StateAsync(Player player, bool on) =>
        player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == Boost && f.U16(17) > 0 == on, what: on ? "the state" : "its end");

    [Test]
    public async Task An_event_state_is_on_everybody_and_on_who_comes_in_until_the_operator_ends_it()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() }, new Setup { At = Places.Quiet() });
        var (admin, player) = (players[0], players[1]);
        Player.MarkAll(players);
        (await admin.CommandAsync($"/event_state add {Boost} 1")).Should().Be($"State {Boost} is on every player.");
        try
        {
            foreach (var each in players)
            {
                await StateAsync(each, true);
                (await each.LineAsync("@NOTICE", "@444")).Should().Contain("#@skill_name@#");
            }

            var late = await EnterAsync(new Setup { At = Places.Quiet() });
            await late.UntilAsync(() => late.Everything(505).Any(f => f.I32(13) == Boost && f.U16(17) > 0), "the state at the entry");

            // It is the event's, not the character's: it comes back once, and not at all when the event is over.
            await player.ReconnectAsync();
            await player.UntilAsync(() => player.Everything(505).Any(f => f.I32(13) == Boost && f.U16(17) > 0), "the state again");
        }
        finally
        {
            admin.Mark();
            player.Mark();
            (await admin.CommandAsync($"/event_state remove {Boost}")).Should().Be($"State {Boost} is over.");
        }

        await StateAsync(admin, false);
        await StateAsync(player, false);
        await player.ReconnectAsync();
        await player.SettleAsync();
        player.Received(505).Should().NotContain(f => f.I32(13) == Boost && f.U16(17) > 0);
    }

    [Test]
    public async Task A_world_state_lasts_its_time()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() }, new Setup { At = Places.Quiet() });
        Player.MarkAll(players);
        (await players[0].CommandAsync($"/world_state {Boost} 1 2s")).Should().StartWith($"State {Boost} given to ");
        foreach (var player in players) await StateAsync(player, true);
        foreach (var player in players) await StateAsync(player, false);
        (await players[0].CommandAsync("/event_state")).Should().Be("No event state.");
    }

    [Test]
    public async Task The_monsters_drop_the_items_of_an_event_and_a_gift_falls_to_a_player()
    {
        var hunter = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        var drop = (await hunter.CommandAsync($"/event_drop add {Prize} 3600 1h")).Split(' ')[2];
        // One is due each second: by now every death gives one.
        await Task.Delay(2_100);
        await hunter.SlayAsync(hunter.NearestMonster());
        await hunter.UntilAsync(() => hunter.World.Values.Any(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Prize), "the item of the event");
        var item = hunter.World.Values.First(o => o.Kind == Seen.ItemKind && Player.ResourceOf(o) == Prize);
        await hunter.WalkToAsync(item);
        (await hunter.TakeAsync(item)).Should().Be(ResultCode.Success);
        await hunter.UntilAsync(() => hunter.CountOf(Prize) == 1, "the item in the bag");
        (hunter.Item(Prize).Flag & 1u << 4).Should().NotBe(0u, "marked as an event's (ITEM_FLAG_EVENT)");
        (await hunter.CommandAsync("/event_drop")).Should().MatchRegex($"item {Prize}, 359\\d of 3600 left");
        (await hunter.CommandAsync($"/event_drop remove {drop}")).Should().Be($"Event drop {drop} is over.");

        hunter.Mark();
        var gift = (await hunter.CommandAsync($"/event_supply add {Prize} 1 2s 1 1")).Split(' ')[2];
        await hunter.UntilAsync(() => hunter.CountOf(Prize) == 2, "the gift");
        (await hunter.LineAsync("@NOTICE", "@955")).Should().Contain(hunter.Name);
        await Task.Delay(1_100);
        (await hunter.CommandAsync($"/event_supply remove {gift}")).Should().Be($"No event gift {gift}.", "it was the only one");
    }

    [Test]
    public async Task A_dungeon_has_its_rate()
    {
        var admin = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        (await admin.CommandAsync($"/dungeon_rate {Places.RaidDungeon} 2 1h")).Should().Be($"Dungeon {Places.RaidDungeon}: drops x2.");
        (await admin.CommandAsync("/dungeon_rate")).Should().StartWith($"Dungeon {Places.RaidDungeon}: drops x2, until ");
        await admin.CommandAsync($"/dungeon_rate {Places.RaidDungeon} 1 1h");
        (await admin.CommandAsync("/dungeon_rate")).Should().Be("No dungeon rate.");
        (await admin.CommandAsync("/dungeon_rate 5 2 1h")).Should().Be("Dungeon 5 does not exist.");
    }
}
