#nullable disable
using System;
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
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The items of limited duration: when their clock runs, when it stands still, and what is left once it ran out.</summary>
[TestFixture]
public class ItemPeriodTests
{
    /// <summary>One that decreases always, one that decreases in the game, one that stays.</summary>
    private const int Rented = 1, Played = 2, Plain = 3;

    private static readonly DateTime Now = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Catalog : IItemMatchCatalog
    {
        public bool TryGetFields(long code, out ItemMatchFields fields)
        {
            fields = new ItemMatchFields((int)code, ItemGroup.Etc, default, 1, ItemWearType.None)
            {
                Birth = code switch
                {
                    Rented => new ItemBirthFields(1, 0, 0, Period: 3600, Decrease: ItemDecreaseTimeType.DecreaseAlways),
                    Played => new ItemBirthFields(1, 0, 0, Period: 600, Decrease: ItemDecreaseTimeType.DecreaseInGame),
                    _ => new ItemBirthFields(1, 0, 0),
                }
            };
            return true;
        }
    }

    private readonly Catalog _catalog = new();
    private DbContextOptions<TelecasterContext> _options;
    private CharacterService _service;

    [SetUp]
    public async Task SetUp()
    {
        _options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        _service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>(), itemTemplates: _catalog,
            itemUse: ItemPileTests.Joinable(Rented, Plain));
        await using var db = new TelecasterContext(_options);
        db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Ana", AccountId = 7, AccountName = "ana", Race = 4 });
        await db.SaveChangesAsync();
    }

    private async Task<ItemEntity[]> BagAsync()
    {
        await using var db = new TelecasterContext(_options);
        return await db.Items.AsNoTracking().OrderBy(i => i.Idx).ToArrayAsync();
    }

    private async Task ChangeAsync(Action<ItemEntity> change)
    {
        await using var db = new TelecasterContext(_options);
        foreach (var item in await db.Items.ToListAsync()) change(item);
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task The_period_begins_with_the_item()
    {
        var rented = await _service.AddItemAsync("Ana", Rented, 1);
        var played = await _service.AddItemAsync("Ana", Played, 1);
        var plain = await _service.AddItemAsync("Ana", Plain, 1);

        ItemPeriod.SecondsLeft(rented).Should().BeInRange(3595, 3600);
        rented.RemainingTime.Should().Be(0, "its end never moves");
        ItemPeriod.SecondsLeft(played).Should().BeInRange(595, 600);
        played.RemainingTime.Should().Be(600);
        (ItemPeriod.IsLimited(rented), ItemPeriod.IsLimited(played), ItemPeriod.IsLimited(plain)).Should().Be((true, true, false));
        ItemPeriod.SecondsLeft(plain).Should().Be(0);
        ItemFixedInfo.FromItem(rented).RemainTime.Should().BeInRange(3595, 3600);
    }

    [Test]
    public void An_in_game_clock_stands_still_while_its_owner_is_away()
    {
        var item = new ItemEntity { RemainingTime = 600, ExpiresAt = Now.AddSeconds(600) };

        ItemPeriod.Mark(item, Now.AddSeconds(100)).Should().BeTrue();
        (item.RemainingTime, item.ExpiresAt).Should().Be((500, (DateTime?)Now.AddSeconds(600)), "saved while it runs");
        ItemPeriod.Pause(item, Now.AddSeconds(200)).Should().BeTrue();
        (item.RemainingTime, item.ExpiresAt).Should().Be((400, (DateTime?)null));
        ItemPeriod.Pause(item, Now.AddDays(1)).Should().BeFalse("it is paused already");
        ItemPeriod.IsExpired(item, Now.AddDays(9)).Should().BeFalse();
        ItemPeriod.SecondsLeft(item, Now.AddDays(9)).Should().Be(400);

        ItemPeriod.Resume(item, Now.AddDays(9)).Should().BeTrue();
        item.ExpiresAt.Should().Be(Now.AddDays(9).AddSeconds(400));
    }

    [Test]
    public void The_other_clock_never_stops()
    {
        var item = new ItemEntity { ExpiresAt = Now.AddSeconds(600) };

        ItemPeriod.Pause(item, Now).Should().BeFalse();
        ItemPeriod.Mark(item, Now).Should().BeFalse();
        ItemPeriod.Resume(item, Now.AddDays(1)).Should().BeFalse();
        item.ExpiresAt.Should().Be(Now.AddSeconds(600));
        ItemPeriod.IsExpired(item, Now.AddSeconds(599)).Should().BeFalse();
        ItemPeriod.IsExpired(item, Now.AddSeconds(600)).Should().BeTrue();
        ItemPeriod.SecondsLeft(item, Now.AddDays(1)).Should().Be(1, "0 would show a permanent item");
    }

    [Test]
    public void The_next_end_counts_the_elements_too()
    {
        ItemPeriod.Next(new[] { new ItemEntity() }).Should().BeNull();
        ItemPeriod.Next(new[]
        {
            new ItemEntity { ExpiresAt = Now.AddHours(2) },
            new ItemEntity { ElementalEffectType = ElementalType.Fire, ElementalEffectExpireTime = Now.AddHours(1) },
            new ItemEntity { ElementalEffectExpireTime = Now },
        }).Should().Be(Now.AddHours(1), "a date without an element ends nothing");
    }

    [Test]
    public void The_storage_stops_an_in_game_clock()
    {
        var item = new ItemEntity { RemainingTime = 600, ExpiresAt = DateTime.UtcNow.AddSeconds(300) };

        StorageRules.Own(item, storage: true, 1, 7);
        item.ExpiresAt.Should().BeNull();
        item.RemainingTime.Should().BeInRange(299, 301);

        StorageRules.Own(item, storage: false, 1, 7);
        ItemPeriod.SecondsLeft(item).Should().BeInRange(299, 301);
    }

    [Test]
    public async Task Two_items_that_do_not_end_together_do_not_pile_up()
    {
        await _service.AddItemAsync("Ana", Rented, 1);
        await ChangeAsync(item => item.ExpiresAt = item.ExpiresAt.Value.AddMinutes(-5));
        await _service.AddItemAsync("Ana", Rented, 1);
        await _service.AddItemAsync("Ana", Plain, 1);
        await _service.AddItemAsync("Ana", Plain, 1);

        (await BagAsync()).Select(item => item.Amount).Should().Equal(1L, 1L, 2L);
    }

    [Test]
    public async Task What_ran_out_leaves_the_bag_and_an_element_leaves_its_item()
    {
        await _service.AddItemAsync("Ana", Rented, 1);
        await _service.AddItemAsync("Ana", Plain, 1);
        await _service.AddItemAsync("Ana", Played, 1);
        await ChangeAsync(item =>
        {
            if (item.ItemResourceId == Rented) item.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            if (item.ItemResourceId != Plain) return;
            item.ElementalEffectType = ElementalType.Fire;
            item.ElementalEffectAttackPoint = 5;
            item.ElementalEffectExpireTime = DateTime.UtcNow.AddSeconds(-1);
        });

        var gone = await _service.RemoveExpiredItemsAsync("Ana");

        gone.Removed.Should().ContainSingle().Which.ItemResourceId.Should().Be(Rented);
        gone.Faded.Should().ContainSingle().Which.ItemResourceId.Should().Be(Plain);
        var bag = await BagAsync();
        bag.Select(item => item.ItemResourceId).Should().Equal(Plain, Played);
        bag.Select(item => item.Idx).Should().Equal(InventoryArrange.FirstIndex, InventoryArrange.FirstIndex + 1);
        (bag[0].ElementalEffectType, bag[0].ElementalEffectAttackPoint, bag[0].ElementalEffectExpireTime)
            .Should().Be((ElementalType.None, 0, (DateTime?)null));
        (await _service.RemoveExpiredItemsAsync("Ana")).Removed.Should().BeEmpty();
    }

    [Test]
    public async Task Leaving_stops_the_in_game_clocks_and_coming_back_starts_them()
    {
        await _service.AddItemAsync("Ana", Played, 1);
        await ChangeAsync(item => item.ExpiresAt = DateTime.UtcNow.AddSeconds(100));

        await _service.SaveItemClocksAsync("Ana", leaving: false);
        (await BagAsync()).Single().RemainingTime.Should().BeInRange(99, 101);
        await _service.SaveItemClocksAsync("Ana", leaving: true);
        (await BagAsync()).Single().ExpiresAt.Should().BeNull();

        await _service.GetCharacterForWorldEntryAsync("Ana", "ana");
        ItemPeriod.SecondsLeft((await BagAsync()).Single()).Should().BeInRange(99, 101);
    }

    [Test]
    public async Task What_was_held_before_the_periods_gets_a_full_one()
    {
        await using (var db = new TelecasterContext(_options))
        {
            db.Items.AddRange(new ItemEntity { Id = 1, CharacterId = 1, ItemResourceId = Rented },
                new ItemEntity { Id = 2, CharacterId = 1, ItemResourceId = Played },
                new ItemEntity { Id = 3, CharacterId = 1, ItemResourceId = Plain, RemainingTime = 50 },
                new ItemEntity { Id = 4, CharacterId = 1, ItemResourceId = Plain });
            await db.SaveChangesAsync();
        }

        await using (var db = new TelecasterContext(_options)) (await ItemPeriodBackfill.RunAsync(db, _catalog)).Should().Be(3);

        var bag = (await BagAsync()).OrderBy(item => item.Id).ToArray();
        ItemPeriod.SecondsLeft(bag[0]).Should().BeInRange(3595, 3600);
        (bag[1].RemainingTime, bag[1].ExpiresAt).Should().Be((600, (DateTime?)null), "it waits for its owner");
        ItemPeriod.SecondsLeft(bag[2]).Should().BeInRange(45, 50);
        bag[2].RemainingTime.Should().Be(0);
        ItemPeriod.IsLimited(bag[3]).Should().BeFalse();
    }
}
