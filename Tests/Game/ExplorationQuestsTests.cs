using FluentAssertions;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>The 24 quests "find the altar of a dungeon", which no official table gives to anybody.</summary>
[TestFixture]
public class ExplorationQuestsTests
{
    [Test]
    public void Six_dungeons_of_four_quests_have_a_keeper()
    {
        var all = Enumerable.Range(10180, 60).Where(ExplorationQuests.Contains).ToArray();
        all.Should().HaveCount(24);
        all.Should().Contain(new[] { 10186, 10189, 10194, 10202, 10210, 10218, 10226, 10229 }).And.NotContain(new[] { 10190, 10185, 10230 });
        all.Select(ExplorationQuests.KeeperOf).Distinct().Should().BeEquivalentTo(new[] { 4088, 4085, 4089, 4095, 11128, 4097 });
        ExplorationQuests.KeeperOf(10190).Should().Be(0);
        ExplorationQuests.TitleOf(10190).Should().BeNull("the client knows that one");
    }

    [TestCase(10186, "Dungeon Exploration: Relics of Arid Moonlight")]
    [TestCase(10197, "Dungeon Exploration, Time Attack 3: Lost Mines")]
    public void The_menu_names_a_quest_whose_title_the_client_cannot_read(int quest, string title) =>
        ExplorationQuests.TitleOf(quest).Should().Be(title);

    [Test]
    public void A_quest_is_reached_where_its_lord_stands_in_the_dungeon_or_its_twin()
    {
        ExplorationQuests.IsReached(10186, 220700, 75100).Should().BeTrue();
        ExplorationQuests.IsReached(10189, 220700, 123500).Should().BeTrue("the twin map");
        ExplorationQuests.IsReached(10186, 221298 + 119, 75100).Should().BeTrue("a few steps away");
        ExplorationQuests.IsReached(10186, 221298 + 121, 75100).Should().BeFalse();
        ExplorationQuests.IsReached(10194, 220700, 75100).Should().BeFalse("another dungeon");
        ExplorationQuests.IsReached(10190, 220700, 75100).Should().BeFalse("another quest");

        ExplorationQuests.AnyReached(new HashSet<int> { 1005, 10187 }, 220700, 75100).Should().BeTrue();
        ExplorationQuests.AnyReached(new HashSet<int> { 1005, 10194 }, 220700, 75100).Should().BeFalse();
        ExplorationQuests.AnyReached(new HashSet<int>(), 220700, 75100).Should().BeFalse();
    }
}
