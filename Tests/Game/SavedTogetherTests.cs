using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Weight;

namespace Tests.Game;

/// <summary>What must reach the database in one save, on the real stores: a server that stops leaves all of it or nothing.</summary>
[TestFixture]
public class SavedTogetherTests
{
    private DbContextOptions<TelecasterContext> _options = null!;
    private IInventoryChangeFeed _bags = null!;

    [SetUp]
    public async Task SetUp()
    {
        _options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), options => options.EnableNullChecks(false)).Options;
        _bags = A.Fake<IInventoryChangeFeed>();
        await using var db = new TelecasterContext(_options);
        db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Ana", Gold = 100, HuntaholicPoint = 9 });
        db.Characters.Add(new CharacterEntity { Id = 2, CharacterName = "Bo" });
        db.Items.AddRange(Item(10, 500, 3, 1), Item(11, 501, 1, 2), Item(20, 500, 5, 1, character: 2),
            Item(60, 540014, 1, 3, flag: CreatureRules.WithSummonFlag(ItemFlag.None)));
        db.Summons.Add(new SummonEntity { Id = 9, CharacterId = 1, CardItemId = 60, SummonResourceId = 2101, Lv = 4, Exp = 43 });
        await db.SaveChangesAsync();
    }

    private static ItemEntity Item(long id, int code, long amount, int index, long character = 1, ItemFlag flag = ItemFlag.None) => new()
        { Id = id, CharacterId = character, ItemResourceId = code, Amount = amount, Idx = index, WearInfo = ItemWearType.None, Flag = flag };

    private CharacterService Characters() => new(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
        new CharacterGate(), NullLogger<CharacterService>.Instance);

    private CreatureFarmStore Farm() => new(_options, new CharacterGate(), ItemRights.SessionOnly, _bags, A.Fake<ICreatureCatalog>());

    private async Task<(CharacterEntity Ana, ItemEntity[] Bag)> ReadAsync()
    {
        await using var db = new TelecasterContext(_options);
        return (await db.Characters.SingleAsync(c => c.Id == 1),
            await db.Items.Where(item => item.CharacterId == 1).OrderBy(item => item.Idx).ToArrayAsync());
    }

    [Test]
    public async Task A_sale_takes_the_item_and_pays_in_one_save()
    {
        var deal = await Characters().DealAsync("Ana", new ItemDeal { TakenHandle = 10, TakenCount = _ => 2, Purse = () => new Purse(900) });

        deal.Done.Should().BeTrue();
        (deal.Taken.Removed, deal.Taken.Remaining).Should().Be((2, 1));
        var (ana, bag) = await ReadAsync();
        ana.Gold.Should().Be(900);
        ana.HuntaholicPoint.Should().Be(9, "a deal without points leaves them");
        bag.Single(item => item.Id == 10).Amount.Should().Be(1);
    }

    [Test]
    public async Task A_bag_gives_all_it_holds_at_the_end_of_the_inventory()
    {
        var deal = await Characters().DealAsync("Ana", new ItemDeal
        {
            TakenHandle = 11, TakenCount = _ => 1, Purse = () => new Purse(150, 4),
            Given = new[] { new ItemGrant(700, 2), new ItemGrant(701, 1, new long[] { 5, 6, 0, 0 }) }
        });

        deal.Given.Select(item => (item.ItemResourceId, item.Amount)).Should().Equal((700, 2), (701, 1));
        var (ana, bag) = await ReadAsync();
        (ana.Gold, ana.HuntaholicPoint).Should().Be((150, 4));
        bag.Select(item => (int)item.ItemResourceId).Should().Equal(500, 540014, 700, 701);
        bag.Select(item => item.Idx).Should().Equal(1, 2, 3, 4);
        bag[3].SocketItemIds.Should().StartWith(new long[] { 5, 6 });
    }

    [Test]
    public async Task A_reward_of_the_donations_is_paid_in_the_save_that_gives_it()
    {
        await Characters().DealAsync("Ana", new ItemDeal
            { Given = new[] { new ItemGrant(700, 1) }, Purse = () => new Purse(100, ImmoralPoint: -12.5m) });

        var (ana, bag) = await ReadAsync();
        (ana.Gold, ana.HuntaholicPoint, ana.ImmoralPoint).Should().Be((100, 9, -12.5m));
        bag.Should().HaveCount(4);
    }

    [TestCase(10u, 0, TestName = "A_deal_judged_wrong_writes_nothing")]
    [TestCase(10u, 4, TestName = "A_deal_for_more_than_is_held_writes_nothing")]
    [TestCase(20u, 1, TestName = "A_deal_on_the_item_of_another_writes_nothing")]
    public async Task A_refused_deal_writes_nothing(uint handle, int count)
    {
        var deal = await Characters().DealAsync("Ana", new ItemDeal
            { TakenHandle = handle, TakenCount = _ => count, Given = new[] { new ItemGrant(700, 1) }, Purse = () => new Purse(1_000_000) });

        deal.Done.Should().BeFalse();
        deal.Taken.Removed.Should().Be(0);
        var (ana, bag) = await ReadAsync();
        ana.Gold.Should().Be(100);
        bag.Should().HaveCount(3);
    }

    private static FarmedSummonDeposit Deposit(params GameActionPackets.EraseItemRequest[] spent) =>
        new("Ana", 0, 60, 50, false, false, DateTime.UtcNow, 3600) { Spent = spent };

    [Test]
    public async Task A_deposition_takes_its_tickets_with_its_row()
    {
        (await Farm().InsertAsync(Deposit(new(10, 2), new(11, 1)))).Should().NotBe(0);

        var (_, bag) = await ReadAsync();
        bag.Select(item => item.Id).Should().Equal(10, 60);
        bag[0].Amount.Should().Be(1);
        CreatureFarmRules.IsFarmed(bag[1].Flag).Should().BeTrue();
        A.CallTo(() => _bags.Publish("Ana")).MustHaveHappenedOnceExactly();

        (await Farm().InsertAsync(Deposit())).Should().Be(0, "the card is in the farm already");
    }

    [Test]
    public async Task A_deposition_whose_tickets_left_meanwhile_writes_nothing()
    {
        (await Farm().InsertAsync(Deposit(new(10, 2), new(10, 2)))).Should().Be(0, "the same three tickets do not pay twice");
        (await Farm().InsertAsync(Deposit(new GameActionPackets.EraseItemRequest(20, 1)))).Should().Be(0, "another's tickets");

        var (_, bag) = await ReadAsync();
        bag.Select(item => item.Amount).Should().Equal(3, 1, 1);
        CreatureFarmRules.IsFarmed(bag[2].Flag).Should().BeFalse();
        await using var db = new TelecasterContext(_options);
        (await db.CreatureFarms.AnyAsync()).Should().BeFalse();
    }

    [Test]
    public async Task A_retrieval_writes_what_the_farm_earned_with_the_end_of_its_row()
    {
        await Farm().InsertAsync(Deposit());

        (await Farm().RemoveAsync("Bo", 60, 1_000)).Should().BeFalse("another's card");
        (await Farm().RemoveAsync("Ana", 60, 1_000)).Should().BeTrue();

        await using var db = new TelecasterContext(_options);
        (await db.Summons.SingleAsync()).Exp.Should().Be(1_000);
        (await db.CreatureFarms.AnyAsync()).Should().BeFalse();
    }
}
