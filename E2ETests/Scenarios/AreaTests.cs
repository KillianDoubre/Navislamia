namespace Navislamia.E2ETests.Scenarios;

/// <summary>The event areas of the maps: what happens to whoever stands in one.</summary>
public sealed class AreaTests : Scenario
{
    private const int Exploration = 3217;
    private static readonly (int, int) Place = (20568, 30037);

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task An_exploration_quest_is_done_by_reaching_its_place_once()
    {
        var players = await EnterAsync(Explorer(true), Explorer(false));
        foreach (var player in players) await player.CommandAsync("/level 140");
        var (explorer, passerBy) = (players[0], players[1]);

        // A claim from the town is not a visit.
        explorer.Mark();
        explorer.Send(15, 10101, 0);
        await explorer.ExpectNothingAsync(601, during: TimeSpan.FromSeconds(1), what: "the progress of the quest");

        Player.MarkAll(players);
        foreach (var player in players) await player.WarpAsync(Place.Item1, Place.Item2);
        await explorer.ExpectAsync(601, f => f.I32(7) == Exploration, what: "the progress of the quest");
        await explorer.UntilAsync(() => explorer.EverythingLines("@SCRIPT").Any(l => l.Contains("@91000797")), "the line of the place");
        await passerBy.SettleAsync();
        passerBy.EverythingLines("@SCRIPT").Should().NotContain(l => l.Contains("@91000797"));

        await explorer.WarpAsync(Place.Item1 + 5_000, Place.Item2);
        explorer.Mark();
        await explorer.WarpAsync(Place.Item1, Place.Item2);
        await explorer.ExpectNothingAsync(601, during: TimeSpan.FromSeconds(1), what: "a second visit");

        await explorer.ReconnectAsync();
        await using var database = GameWorld.Telecaster();
        database.CharacterQuests.Single(q => q.CharacterId == (long)explorer.Id && q.Code == Exploration).Status[0].Should().Be(1);
        (await database.Characters.FindAsync((long)explorer.Id))!.FlagList.Should().Contain(f => f.Contains("event_area_10101_count"));
    }

    private static Setup Explorer(bool quest) => new()
    {
        Admin = true,
        Character = character =>
        {
            if (quest)
                character.Quests = new List<CharacterQuestEntity>
                {
                    new() { Code = Exploration, StartId = 1, Progress = 1, Value = new int[6], Status = new int[6] }
                };
        }
    };
}
