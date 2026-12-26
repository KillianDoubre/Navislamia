using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Belt;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Pets;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class ItemExpiryTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly List<string> _order = new();
    private ICharacterService _characters;
    private IBeltService _belt;
    private PlayerVisibilityService _players;
    private ItemExpiryService _expiry;

    [SetUp]
    public void SetUp()
    {
        _order.Clear();
        _characters = A.Fake<ICharacterService>();
        _belt = A.Fake<IBeltService>();
        _players = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var equipment = A.Fake<IEquipmentService>(); var creatures = A.Fake<ICreatureService>();
        var pets = A.Fake<IPetSummonService>(); var booths = A.Fake<IBoothTradeService>();
        A.CallTo(() => booths.WithdrawAsync(A<GameClient>._, A<IReadOnlyCollection<uint>>._)).Invokes(() => _order.Add("booth"));
        A.CallTo(() => equipment.TakeOffAsync(A<GameClient>._, A<IReadOnlyCollection<ItemWearType>>._)).Invokes(() => _order.Add("body"));
        A.CallTo(() => creatures.ReleaseItemAsync(A<GameClient>._, A<ItemEntity>._)).Invokes(() => _order.Add("creature"));
        A.CallTo(() => _characters.RemoveExpiredItemsAsync(A<string>._)).Invokes(() => _order.Add("removed"))
            .ReturnsLazily(() => new ExpiredItems(new CharacterEntity(), new[] { Expired(7) }, Array.Empty<ItemEntity>()));
        Carries(Expired(7));
        _expiry = new ItemExpiryService(_players, _characters, equipment, creatures, _belt, pets, booths);
    }

    private static ItemEntity Expired(long id) => new() { Id = id, ItemResourceId = 602700, Amount = 1, ExpiresAt = Now.AddMinutes(-1) };

    private void Carries(params ItemEntity[] items) =>
        A.CallTo(() => _characters.GetCarriedItemsAsync(A<string>._)).Returns(items);

    private (GameClient Client, StorageTestHarness.FrameConnection Wire) Player(uint handle, long nextExpiry)
    {
        var wire = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(wire, playerVisibilityService: _players);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = handle; info.CharacterName = "P" + handle; info.CreatureCardsLoaded = true;
        info.NextItemExpiry = nextExpiry;
        _players.Registry.Register(handle, client);
        return (client, wire);
    }

    [Test]
    public void The_bag_is_only_read_when_something_in_it_has_run_out()
    {
        Player(1, 0); Player(2, Now.AddSeconds(1).Ticks); Player(3, Now.Ticks);

        _expiry.Tick(Now);

        A.CallTo(() => _characters.GetCarriedItemsAsync("P3")).MustHaveHappenedOnceExactly();
        A.CallTo(() => _characters.GetCarriedItemsAsync(A<string>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task Whatever_holds_the_item_lets_go_of_it_before_it_disappears()
    {
        var (client, wire) = Player(1, Now.Ticks);

        await _expiry.RemoveExpiredAsync(client);

        _order.Should().Equal("booth", "body", "creature", "removed");
        wire.Sent.Should().HaveCount(2, "the item is destroyed, then the player is told");
    }

    [Test]
    public async Task Two_ticks_during_one_removal_remove_once()
    {
        var (client, _) = Player(1, Now.Ticks);
        var reading = new TaskCompletionSource<ItemEntity[]>();
        A.CallTo(() => _characters.GetCarriedItemsAsync(A<string>._)).Returns(reading.Task);

        var first = _expiry.RemoveExpiredAsync(client);
        _expiry.Tick(Now); _expiry.Tick(Now);
        reading.SetResult([Expired(7)]);
        await first;

        A.CallTo(() => _characters.RemoveExpiredItemsAsync(A<string>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task A_belt_that_cannot_change_keeps_its_card_until_it_can()
    {
        var (client, _) = Player(1, Now.Ticks);
        var info = StorageTestHarness.Session(client);
        info.BeltItemIds = new long[] { 7 };

        await _expiry.RemoveExpiredAsync(client);
        A.CallTo(() => _characters.RemoveExpiredItemsAsync(A<string>._)).MustNotHaveHappened();

        A.CallTo(() => _belt.PutOffAsync(client, 0)).Invokes(() => info.BeltItemIds[0] = 0);
        await _expiry.RemoveExpiredAsync(client);
        A.CallTo(() => _characters.RemoveExpiredItemsAsync(A<string>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task A_database_that_fails_leaves_the_item_for_the_next_second()
    {
        var (client, wire) = Player(1, Now.Ticks);
        A.CallTo(() => _characters.GetCarriedItemsAsync(A<string>._)).Throws(new InvalidOperationException("down")).Once();

        await _expiry.RemoveExpiredAsync(client);
        wire.Sent.Should().BeEmpty();
        await _expiry.RemoveExpiredAsync(client);

        wire.Sent.Should().HaveCount(2);
    }
}
