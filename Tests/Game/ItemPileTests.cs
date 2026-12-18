#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Auction;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// <c>StructInventory::Push</c>/<c>FindJoinablePair</c>: a joinable item received goes onto the first pile of the same
/// code, enhance and level, whichever way it comes; every other item takes a row of its own.
/// </summary>
[TestFixture]
public class ItemPileTests
{
    private const int Potion = 603001;
    private const int Sword = 101221;

    private DbContextOptions<TelecasterContext> _options;
    private CharacterService _service;

    /// <summary>A catalogue where only these codes carry <c>FLAG_JOIN</c>.</summary>
    public static IItemUseCatalog Joinable(params int[] codes)
    {
        var flags = A.Fake<IItemUseCatalog>();
        foreach (var code in codes) A.CallTo(() => flags.UseFlags(code)).Returns(1 << 6);
        return flags;
    }

    [SetUp]
    public async Task SetUp()
    {
        _options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        _service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>(), itemUse: Joinable(Potion));
        await using var db = Db();
        db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Ana", AccountId = 7, AccountName = "ana", Race = 4 });
        db.Characters.Add(new CharacterEntity { Id = 2, CharacterName = "Bea", AccountId = 8, AccountName = "bea" });
        await db.SaveChangesAsync();
    }

    private TelecasterContext Db() => new(_options);

    private static ItemEntity Pile(long id, long amount, int? owner = 1, int code = Potion, uint enhance = 0, uint level = 1,
        int idx = 1) => new()
    {
        Id = id, CharacterId = owner, ItemResourceId = code, Amount = amount, Enhance = enhance, Level = level, Idx = idx,
        WearInfo = ItemWearType.None, SocketItemIds = new long[4]
    };

    private async Task Seed(params ItemEntity[] items)
    {
        await using var db = Db();
        db.Items.AddRange(items);
        await db.SaveChangesAsync();
    }

    private async Task<ItemEntity[]> Bag(long character = 1)
    {
        await using var db = Db();
        return await db.Items.AsNoTracking().Where(i => i.CharacterId == character).OrderBy(i => i.Idx).ToArrayAsync();
    }

    // ---- the rule ------------------------------------------------------------------------------------------

    [Test]
    public void APileJoinsTheFirstOfTheSameCodeEnhanceAndLevel()
    {
        var flags = Joinable(Potion);
        var first = Pile(10, 5, idx: 2);
        var bag = new[] { Pile(11, 5, idx: 3), first, Pile(12, 1, enhance: 1), Pile(13, 1, level: 2), Pile(14, 1, code: Sword) };

        ItemPiles.FindJoinable(bag, Pile(0, 1), flags).Should().BeSameAs(first);
        ItemPiles.FindJoinable(bag, first, flags).Id.Should().Be(11, "an item never joins itself");
        ItemPiles.FindJoinable(bag, Pile(0, 1, enhance: 2), flags).Should().BeNull();
        ItemPiles.FindJoinable(bag, Pile(0, 1, code: Sword), flags).Should().BeNull("a sword is not joinable");
        ItemPiles.FindJoinable(bag, Pile(0, 1), null).Should().BeNull("without the item flags nothing joins");
    }

    [Test]
    public void ABoundCardASocketedOrATimedItemStaysAlone()
    {
        var flags = Joinable(Potion);
        var bag = new[] { Pile(10, 5) };
        var bound = Pile(0, 1); bound.Flag = unchecked((ItemFlag)(int)0x80000000);
        var socketed = Pile(0, 1); socketed.SocketItemIds[0] = 9;
        var timed = Pile(0, 1); timed.RemainingTime = 60;
        var noSockets = Pile(0, 1); noSockets.SocketItemIds = null;

        ItemPiles.FindJoinable(bag, bound, flags).Should().BeNull();
        ItemPiles.FindJoinable(bag, socketed, flags).Should().BeNull("its sockets would be lost");
        ItemPiles.FindJoinable(bag, timed, flags).Should().BeNull("its time would be lost");
        ItemPiles.FindJoinable(bag, noSockets, flags).Should().NotBeNull("no socket and four empty ones are the same");
    }

    [Test]
    public void APileOnSaleOrOnACreatureIsNotJoined()
    {
        var flags = Joinable(Potion);
        var onSale = Pile(10, 5); onSale.AuctionId = 3;
        var kept = Pile(11, 5); kept.StorageId = 3;
        var held = Pile(12, 5); held.EquippedBySummonId = 3;
        ItemPiles.FindJoinable(new[] { onSale, kept, held }, Pile(0, 1), flags).Should().BeNull();

        var worn = Pile(13, 5); worn.WearInfo = ItemWearType.Shield;
        ItemPiles.FindJoinable(new[] { worn }, Pile(0, 1), flags).Should().BeSameAs(worn,
            "FindJoinablePair does not look at the wear: arrows picked up fill the quiver");
    }

    [Test]
    public void AnOldItemWrittenWithoutALevelIsOfTheFirstLevel()
    {
        var flags = Joinable(Potion);
        var old = Pile(10, 5, level: 0);
        ItemPiles.FindJoinable(new[] { old }, Pile(0, 1), flags).Should().BeSameAs(old);
        ItemPiles.FindJoinable(new[] { old }, Pile(0, 1, level: 2), flags).Should().BeNull();
    }

    // ---- items added ---------------------------------------------------------------------------------------

    [Test]
    public async Task AnItemAddedJoinsItsPile()
    {
        await Seed(Pile(10, 5));

        var added = await _service.AddItemAsync("Ana", Potion, 3);

        added.Id.Should().Be(10);
        added.Amount.Should().Be(8, "the record sent is the pile's");
        (await Bag()).Should().ContainSingle().Which.Amount.Should().Be(8);
    }

    [Test]
    public async Task AnItemThatIsNotJoinableTakesARowOfItsOwn()
    {
        await Seed(Pile(10, 1, code: Sword));

        (await _service.AddItemAsync("Ana", Sword, 1)).Id.Should().NotBe(10);

        (await Bag()).Should().HaveCount(2);
    }

    [Test]
    public async Task AnItemAddedWithSocketsKeepsThem()
    {
        await Seed(Pile(10, 5));

        var added = await _service.AddItemAsync("Ana", Potion, 1, new long[] { 100, 200, 0 });

        added.Id.Should().NotBe(10);
        (await Bag()).Select(i => i.Amount).Should().Equal(5, 1);
    }

    // ---- items changing hands ------------------------------------------------------------------------------

    private Task<ItemTransferResult> Transfer(long count, uint handle = 10) => _service.TransferItemsAsync(
        new ItemTransfer("Ana", "Bea", new[] { new ItemTransferLine(handle, count) }, 0, 0));

    [Test]
    public async Task AWholePileSoldJoinsTheBuyersAndItsRowGoes()
    {
        await Seed(Pile(10, 5), Pile(20, 7, owner: 2));

        var moved = (await Transfer(5)).Moved.Single();

        moved.GiverHandle.Should().Be(10); moved.GiverRemaining.Should().Be(0);
        moved.Received.Id.Should().Be(20);
        (await Bag()).Should().BeEmpty();
        (await Bag(2)).Should().ContainSingle().Which.Amount.Should().Be(12);
    }

    [Test]
    public async Task PartOfAPileSoldJoinsTheBuyers()
    {
        await Seed(Pile(10, 5), Pile(20, 7, owner: 2));

        (await Transfer(2)).Moved.Single().GiverRemaining.Should().Be(3);

        (await Bag()).Should().ContainSingle().Which.Amount.Should().Be(3);
        (await Bag(2)).Should().ContainSingle().Which.Amount.Should().Be(9);
    }

    [Test]
    public async Task ATradeOfTheSameItemBothWaysKeepsEveryUnit()
    {
        await Seed(Pile(10, 5), Pile(20, 7, owner: 2));

        var result = await _service.ExchangeItemsAsync(new ItemExchange("Ana", "Bea",
            new[] { new ItemTransferLine(10, 5) }, new[] { new ItemTransferLine(20, 7) }, 0, 0));

        result.Outcome.Should().Be(ItemTransferOutcome.Success);
        (await Bag()).Sum(i => i.Amount).Should().Be(7);
        (await Bag(2)).Sum(i => i.Amount).Should().Be(5);
    }

    // ---- crafting ------------------------------------------------------------------------------------------

    [Test]
    public async Task AnItemMadeJoinsItsPileAndTwoDrawsMakeOne()
    {
        await Seed(Pile(10, 5), Pile(11, 1, code: 900, idx: 2));
        var plan = new CraftPlan(ResultCode.Success, new[] { new CraftConsumption(11, 1) }, null, Array.Empty<uint>())
            { Created = new[] { new CraftCreation(Potion, 2, 1), new CraftCreation(Potion, 1, 1), new CraftCreation(Sword, 1, 1) } };

        var commit = await _service.ApplyMixAsync("Ana", plan);

        var applied = commit.Value.Should().BeOfType<CraftCommitted>().Subject;
        applied.Created.Should().HaveCount(3, "one entry per item made, so each keeps its place in the plan");
        applied.Created.Take(2).Should().OnlyContain(i => i.Id == 10);
        (await Bag()).Select(i => (i.ItemResourceId, i.Amount)).Should().Equal((Potion, 8), (Sword, 1));
    }

    // ---- storage -------------------------------------------------------------------------------------------

    private StorageRepository Storage() => new(_options, Joinable(Potion));

    private static ItemEntity Stored(long id, long amount, int code = Potion, int idx = 0)
    {
        var item = Pile(id, amount, owner: null, code: code, idx: idx);
        item.AccountId = 7;
        return item;
    }

    [Test]
    public async Task ADepositJoinsTheStoredPile()
    {
        await Seed(Pile(10, 5), Stored(30, 100));

        var whole = await Storage().MoveAsync("Ana", 10, toStorage: true, count: 5);

        whole.Outcome.Should().Be(StorageMoveOutcome.Moved);
        whole.Destination.Id.Should().Be(30); whole.Destination.Amount.Should().Be(105);
        (await Bag()).Should().BeEmpty();
        (await Storage().GetStorageItemsAsync("Ana")).Should().ContainSingle().Which.Amount.Should().Be(105);
    }

    [Test]
    public async Task AWithdrawalJoinsTheCarriedPile()
    {
        await Seed(Pile(10, 5), Stored(30, 100));

        var part = await Storage().MoveAsync("Ana", 30, toStorage: false, count: 40);

        part.Outcome.Should().Be(StorageMoveOutcome.Split);
        part.Destination.Id.Should().Be(10); part.Remaining.Should().Be(60);
        (await Bag()).Should().ContainSingle().Which.Amount.Should().Be(45);
        (await Storage().GetStorageItemsAsync("Ana")).Should().ContainSingle().Which.Amount.Should().Be(60);
    }

    [Test]
    public async Task AFullStorageStillTakesAPileItCanJoin()
    {
        await Seed(Enumerable.Range(0, StorageRules.Capacity)
            .Select(i => Stored(1000 + i, 1, code: i == 0 ? Potion : Sword, idx: i)).ToArray());
        await Seed(Pile(10, 5), Pile(11, 1, code: Sword, idx: 2));

        (await Storage().MoveAsync("Ana", 11, true, 1)).Outcome.Should().Be(StorageMoveOutcome.StorageFull);
        (await Storage().MoveAsync("Ana", 10, true, 5)).Outcome.Should().Be(StorageMoveOutcome.Moved);
    }

    // ---- the auction house's keeping box -------------------------------------------------------------------

    [Test]
    public async Task AnItemTakenFromTheKeepingBoxJoinsItsPile()
    {
        await Seed(Pile(10, 5), Pile(40, 9, owner: null));
        var keeping = new AuctionKeepingEntity { OwnerId = 1, ItemId = 40, ExpireTime = DateTime.UtcNow.AddDays(1) };
        await using (var db = Db()) { db.AuctionKeepings.Add(keeping); await db.SaveChangesAsync(); }

        var outcome = await new AuctionStore(_options, new CharacterGate(), itemUse: Joinable(Potion))
            .TakeAsync(new GoldWrite("Ana", 1, 0), keeping);

        var taken = outcome.Value.Should().BeOfType<TakenKeeping>().Subject;
        taken.Item.Id.Should().Be(10);
        (await Bag()).Should().ContainSingle().Which.Amount.Should().Be(14);
    }

    // ---- the piles older characters hold -------------------------------------------------------------------

    [Test]
    public async Task EnteringTheWorldGathersThePilesOfOlderBags()
    {
        await Seed(Pile(10, 5, idx: 1), Pile(11, 1, code: Sword, idx: 2), Pile(12, 3, idx: 3), Pile(13, 1, code: Sword, idx: 4),
            Pile(14, 2, idx: 5));

        var character = await _service.GetCharacterForWorldEntryAsync("ana", "Ana");

        character.Items.Should().HaveCount(3);
        var bag = await Bag();
        bag.Select(i => (i.Id, i.Amount)).Should().Equal((10, 10), (11, 1), (13, 1));
        bag.Select(i => i.Idx).Should().Equal(1, 2, 3);
    }
}
