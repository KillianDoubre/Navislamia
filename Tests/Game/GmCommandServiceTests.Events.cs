using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.AntiBot;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.WorldEvents;

namespace Tests.Game;

/// <summary>The commands of the operator's events and of the jail.</summary>
public partial class GmCommandServiceTests
{
    private (GmCommandService Service, IWorldEventService Events, WorldEventBook Book, IBotJailService Jail) WithEvents()
    {
        var events = A.Fake<IWorldEventService>();
        var book = new WorldEventBook((string)null!, () => new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc));
        A.CallTo(() => events.Book).Returns(book);
        var jail = A.Fake<IBotJailService>();
        A.CallTo(() => _states.Exists(1001)).Returns(true);
        A.CallTo(() => _items.Contains(910000)).Returns(true);
        var service = new GmCommandService(_warp, _combat, _leveling, _stats, _characters, _items, _monsters,
            new Navislamia.Game.Services.SkillCatalog(new Navislamia.Configuration.Options.SkillCatalogOptions()), _skillCast, _states, _rates,
            parties: _parties, resurrection: _resurrection, guildService: _guilds, worldEvents: events, jail: jail);
        return (service, events, book, jail);
    }

    private static async Task<string> SayAsync(GmCommandService service, GameClient client, StorageTestHarness.FrameConnection connection,
        string line, params GameClient[] everyone)
    {
        connection.Sent.Clear();
        await service.HandleAsync(client, line, everyone);
        return string.Join("\n", Replies(connection).Select(reply => reply.Text));
    }

    [Test]
    public async Task The_events_are_started_listed_and_ended_by_command()
    {
        var (service, events, book, _) = WithEvents();
        var (client, connection) = NewClient(permission: StaffRoles.Admin);
        Task<string> Say(string line) => SayAsync(service, client, connection, line);
        A.CallTo(() => events.AddState(1001, 2)).Returns(true).Once();
        A.CallTo(() => events.GiveWorldState(1001, 3, 60_000)).Returns(12);
        A.CallTo(() => events.SetDungeonRate(130600, 2, TimeSpan.FromHours(1))).Returns(true);

        (await Say("/event_state")).Should().Be("No event state.");
        (await Say("/event_state add 1001 2")).Should().Be("State 1001 is on every player.");
        (await Say("/event_state add 1001 2")).Should().Contain("already runs");
        (await Say("/event_state add 77 1")).Should().Be("State 77 does not exist.");
        (await Say("/event_state remove 1001")).Should().Contain("is not an event's");
        (await Say("/world_state 1001 3 10m")).Should().Be("State 1001 given to 12 players.");
        (await Say("/dungeon_rate 130600 2 1h")).Should().Be("Dungeon 130600: drops x2.");
        (await Say("/dungeon_rate 1 2 1h")).Should().Be("Dungeon 1 does not exist.");

        (await Say("/event_drop add 910000 50 2h")).Should().Be("Event drop 1 started.");
        (await Say("/event_drop add 5 50 2h")).Should().Be("Item 5 does not exist.");
        (await Say("/event_drop")).Should().StartWith("1: item 910000, 50 of 50 left");
        (await Say("/event_supply add 910000 5 2h 1 3")).Should().Be("Event gift 2 started.");
        (await Say("/event_supply")).Should().StartWith("2: item 910000 x1-3, 5 of 5 gifts left");
        (await Say("/event_drop remove 2")).Should().Be("No event drop 2.", "a gift is not a drop");
        (await Say("/event_drop remove 1")).Should().Be("Event drop 1 is over.");
        (await Say("/event_supply remove 2")).Should().Be("Event gift 2 is over.");
        (book.Drops.Count, book.Supplies.Count).Should().Be((0, 0));
    }

    [TestCase("/event_state add 1001")] [TestCase("/event_state remove")] [TestCase("/event_state add 1001 70000")]
    [TestCase("/world_state 1001 3")] [TestCase("/world_state 1001 3 long")] [TestCase("/event_drop add 910000 0 2h")]
    [TestCase("/event_drop add 910000 -5 2h")] [TestCase("/event_supply add 910000 5 2h 3 1")] [TestCase("/event_supply add 910000 5 2h 1 2 3")]
    [TestCase("/event_supply add 910000 99999999999 2h")] [TestCase("/dungeon_rate 130600")] [TestCase("/dungeon_rate 130600 100000 1h")]
    [TestCase("/set_auto_user")] [TestCase("/set_auto_user Bob 2")]
    public async Task A_badly_typed_event_command_changes_nothing(string line)
    {
        var (service, events, book, jail) = WithEvents();
        var (client, connection) = NewClient(permission: StaffRoles.Admin);
        (await SayAsync(service, client, connection, line)).Should().StartWith("Usage: /");
        (book.Drops.Count, book.Supplies.Count).Should().Be((0, 0));
        A.CallTo(events).Where(call => call.Method.Name != "get_Book").MustNotHaveHappened();
        A.CallTo(jail).MustNotHaveHappened();
    }

    [Test]
    public async Task The_staff_flags_a_bot_but_none_of_its_own_tier_and_only_admins_run_events()
    {
        var (service, _, book, jail) = WithEvents();
        var (client, connection) = NewClient(permission: StaffRoles.GameMaster);
        A.CallTo(() => _characters.GetCharacterByNameAsync("Bob")).Returns(new CharacterEntity { CharacterName = "Bob", AccountName = "bobby" });
        A.CallTo(() => _characters.GetCharacterByNameAsync("Boss"))
            .Returns(new CharacterEntity { CharacterName = "Boss", AccountName = "boss", Permission = StaffRoles.Admin });
        A.CallTo(() => _characters.GetCharacterByNameAsync("Nobody")).Returns((CharacterEntity)null!);
        A.CallTo(() => jail.SetAsync("bobby", "Bob", A<bool>._)).Returns(true);

        (await SayAsync(service, client, connection, "/set_auto_user Bob 1")).Should().Be("Bob: auto_user 1.");
        (await SayAsync(service, client, connection, "/set_auto_user Bob 0")).Should().Be("Bob: auto_user 0.");
        (await SayAsync(service, client, connection, "/set_auto_user Boss 1")).Should().Be("Player not found.");
        (await SayAsync(service, client, connection, "/set_auto_user Nobody 1")).Should().Be("Player not found.");
        A.CallTo(() => jail.SetAsync("boss", A<string>._, A<bool>._)).MustNotHaveHappened();

        (await SayAsync(service, client, connection, "/event_drop add 910000 50 2h")).Should().StartWith("Unknown command");
        book.Drops.Should().BeEmpty();
    }
}
