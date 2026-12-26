using System.Buffers.Binary;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Services.WorldEvents;

namespace Tests.Game;

/// <summary>What the operator's events do to the players.</summary>
[TestFixture]
public class WorldEventServiceTests
{
    private DateTime _now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private WorldEventBook _book = null!;
    private ISkillCastService _casts = null!;
    private ICharacterService _characters = null!;
    private WorldEventService _service = null!;
    private PlayerRegistry _registry = null!;

    [SetUp]
    public void SetUp()
    {
        _book = new WorldEventBook((string)null!, () => _now);
        _casts = A.Fake<ISkillCastService>();
        _characters = A.Fake<ICharacterService>();
        _registry = new PlayerRegistry();
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.Exists(1001)).Returns(true);
        A.CallTo(() => states.NameIdOf(1001)).Returns(31001001);
        var players = A.Fake<IPlayerVisibilityService>();
        A.CallTo(() => players.Registry).Returns(_registry);
        _service = new WorldEventService(_book, _casts, states, players, _characters);
    }

    private GameClient Enter(uint handle, bool bot = false)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.CharacterName, info.AutoUsed) = (handle, "P" + handle, bot);
        _registry.Register(handle, client);
        return client;
    }

    private static List<byte[]> Sent(GameClient client) => ((StorageTestHarness.FrameConnection)client.Connection).Sent;

    [Test]
    public void An_event_state_goes_on_everybody_and_on_who_comes_later_until_it_is_removed()
    {
        var (first, second) = (Enter(1), Enter(2));
        _service.AddState(1001, 3).Should().BeTrue();
        foreach (var player in new[] { first, second })
        {
            A.CallTo(() => _casts.ApplyPermanentState(player, 1001, 3)).MustHaveHappenedOnceExactly();
            Encoding.Latin1.GetString(Sent(player).Single()).Should().Contain("@444\v#@skill_name@#\v@31001001");
        }

        _service.AddState(1001, 3).Should().BeFalse("it already runs");
        _service.AddState(9999, 1).Should().BeFalse("no such state");

        var late = Enter(3);
        _service.OnWorldEntry(late);
        A.CallTo(() => _casts.ApplyPermanentState(late, 1001, 3)).MustHaveHappenedOnceExactly();

        _service.RemoveState(1001).Should().BeTrue();
        foreach (var player in new[] { first, second, late })
            A.CallTo(() => _casts.RemoveState(player, 1001)).MustHaveHappenedOnceExactly();
        _service.RemoveState(1001).Should().BeFalse();
    }

    [Test]
    public void A_world_state_is_given_once_and_leaves_nothing_behind()
    {
        var player = Enter(1);
        _service.GiveWorldState(1001, 2, 6000).Should().Be(1);
        A.CallTo(() => _casts.ApplyWorldState(player, 1001, 2, 6000u)).MustHaveHappenedOnceExactly();
        _service.GiveWorldState(9999, 2, 6000).Should().Be(0);
        _book.States.Should().BeEmpty();
    }

    [Test]
    public async Task A_due_gift_goes_to_a_player_who_is_no_bot()
    {
        Enter(1, bot: true);
        A.CallTo(() => _characters.AddEventItemAsync(A<string>._, A<int>._, A<long>._))
            .Returns(new ItemEntity { Id = 7, ItemResourceId = 910001, Amount = 2, SocketItemIds = new long[4] });
        _book.AddSupply(910001, 1, TimeSpan.FromHours(2), 2, 2);
        _now += TimeSpan.FromHours(1);
        await _service.GiveDueAsync();
        _book.Supplies.Single().Left.Should().Be(1, "nobody to give it to: it waits");

        var player = Enter(2);
        await _service.GiveDueAsync();
        await _service.GiveDueAsync();
        A.CallTo(() => _characters.AddEventItemAsync("P2", 910001, 2)).MustHaveHappenedOnceExactly();
        Sent(player).Count(frame => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == 207).Should().Be(1);
    }

    [Test]
    public void Only_a_real_dungeon_has_a_rate() =>
        _service.SetDungeonRate(130600, 2, TimeSpan.FromHours(1)).Should().BeFalse("this server has no dungeon catalogue");
}
