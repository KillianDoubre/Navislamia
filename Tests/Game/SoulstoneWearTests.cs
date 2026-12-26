using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>The stones of the worn items spend their endurance in combat, half a point at a time towards the database.</summary>
[TestFixture]
public class SoulstoneWearTests
{
    private readonly List<(long Item, int Loss)> _written = new();
    private ItemEntity[] _worn;
    private GameClient _client;
    private ConnectionInfo _info;
    private StorageTestHarness.FrameConnection _connection;
    private EtherealWear _wear;

    [SetUp]
    public void SetUp()
    {
        _written.Clear();
        _worn = new[] { Item(1, ItemWearType.Weapon), Item(2, ItemWearType.Shield), Item(3, ItemWearType.Armor),
            Item(4, ItemWearType.Boots, socketed: false) };
        _connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        _client = StorageTestHarness.NewGameClient(_connection);
        _info = StorageTestHarness.Session(_client);
        _info.CharacterName = "Ana";
        _info.CharacterHandle = 7;
        _info.WornItems = _worn;
        var characters = A.Fake<ICharacterService>();
        A.CallTo(() => characters.ConsumeEnduranceAsync("Ana", A<IReadOnlyCollection<long>>._, A<Func<ItemEntity, int>>._)).ReturnsLazily(call =>
        {
            var changed = new List<(ItemEntity, int)>();
            foreach (var item in _worn)
            {
                var loss = call.GetArgument<Func<ItemEntity, int>>(2)(item);
                if (loss == 0) continue;
                _written.Add((item.Id, loss));
                changed.Add((item, item.Endurance));
                item.Endurance = Math.Max(0, item.Endurance - loss);
            }

            return Task.FromResult<IReadOnlyList<(ItemEntity Item, int Before)>>(changed);
        });
        _wear = new EtherealWear(characters, A.Fake<IItemMatchCatalog>(), A.Fake<IJobResourceRepository>());
    }

    private static ItemEntity Item(long id, ItemWearType slot, bool socketed = true) => new()
    {
        Id = id, ItemResourceId = 1, Amount = 1, WearInfo = slot, Endurance = 10 * SoulstoneEndurance.Point,
        SocketItemIds = socketed ? new long[] { 9, 0, 0, 0 } : new long[4],
    };

    [Test]
    public async Task Each_event_wears_the_pieces_it_goes_through()
    {
        _wear.Hit(_client, true, 10);
        _wear.Hit(_client, true, 10, EtherealHit.LeftHand);
        _wear.Hit(_client, true, 10, EtherealHit.Skill);
        _wear.SkillUsed(_client);
        _wear.Hit(_client, false, 10);
        _wear.Hit(_client, false, 0);
        await _wear.FlushAsync(_client);

        _written.Should().Equal((1, SoulstoneEndurance.PerSwing + SoulstoneEndurance.PerSkill),
            (2, SoulstoneEndurance.PerSwing + SoulstoneEndurance.PerSkill), (3, SoulstoneEndurance.PerHitTaken));
        _info.StoneWear.Should().BeEmpty();
    }

    [Test]
    public async Task The_database_hears_of_it_every_half_point_only()
    {
        for (var i = 0; i < 99; i++) _wear.Hit(_client, true, 10);
        await Task.Delay(20);
        _written.Should().BeEmpty();

        _wear.Hit(_client, true, 10);
        await _wear.FlushAsync(_client);
        _written.Should().Equal((1L, 100 * SoulstoneEndurance.PerSwing));
        Inventories().Should().Be(0, "the window still shows ten points");

        for (var i = 0; i < 100; i++) _wear.Hit(_client, true, 10);
        await _wear.FlushAsync(_client);
        Inventories().Should().Be(1, "a whole point is gone");
    }

    [Test]
    public async Task A_piece_without_stones_or_spent_is_left_alone()
    {
        _worn[2].Endurance = 0;
        for (var i = 0; i < 2000; i++) _wear.Hit(_client, false, 10);
        await _wear.FlushAsync(_client);
        _written.Should().BeEmpty();
    }

    private int Inventories() => _connection.Sent.Count(frame => BitConverter.ToUInt16(frame, 4) == (ushort)GamePackets.TM_SC_INVENTORY);

    [TestCase(false, 259)]
    [TestCase(true, 261)]
    public void The_windows_are_opened_by_a_bare_header(bool repair, int id)
    {
        var frame = SoulstonePackets.BuildShowWindow(repair);
        frame.Should().HaveCount(7);
        BitConverter.ToInt32(frame, 0).Should().Be(7);
        BitConverter.ToUInt16(frame, 4).Should().Be((ushort)id);
        frame[6].Should().Be(StorageTestHarness.Checksum(frame));
    }
}
