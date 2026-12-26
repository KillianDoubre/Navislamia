using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class InventoryArrangeTests
{
    private static ItemOrderKey Key(int type, long resourceId, long itemId, long enhance = 0) =>
        new(InventoryArrange.BuildResourceKey(type, resourceId), enhance, itemId);

    [Test]
    public void TheTypesComeInTheOfficialOrder()
    {
        // StructInventory::_ItemArrangeGreater: gear, cards, cubes, charms, soulstones, reusable, consumables, the rest.
        new[] { 0, 1, 2, 3, 4, 5, 6, 7 }.OrderBy(type => InventoryArrange.BuildResourceKey(type, 700000886 - type))
            .Should().Equal(1, 2, 4, 5, 7, 6, 3, 0);
    }

    [Test]
    public void TheItemCodeOrdersATypeAndTheBestEnhancedComesFirst()
    {
        Key(1, 100, 9).CompareTo(Key(1, 200, 1)).Should().BeNegative();
        Key(1, 100, 9, enhance: 5).CompareTo(Key(1, 100, 1, enhance: 2)).Should().BeNegative();
    }

    [Test]
    public void AnUnknownResourceOrTypeComesLast()
    {
        InventoryArrange.BuildUnknownResourceKey(1).Should().BeGreaterThan(InventoryArrange.BuildResourceKey(0, uint.MaxValue));
        InventoryArrange.BuildResourceKey(-1, 1).Should().Be(InventoryArrange.BuildResourceKey(99, 1))
            .And.Be(InventoryArrange.BuildUnknownResourceKey(1));
    }

    [Test]
    public void Apply_SortsItemsAndRenumbersIdxContiguously()
    {
        var potion = new ItemEntity { Id = 10, Idx = 0 };
        var sword = new ItemEntity { Id = 11, Idx = 1 };
        var shield = new ItemEntity { Id = 12, Idx = 2 };
        var items = new[] { potion, sword, shield };
        var keys = new[]
        {
            Key(5, 500, potion.Id),
            Key(1, 100, sword.Id),
            Key(1, 200, shield.Id)
        };

        InventoryArrange.Apply(items, keys).Should().BeTrue();

        items.Should().Equal(sword, shield, potion);
        sword.Idx.Should().Be(1);
        shield.Idx.Should().Be(2);
        potion.Idx.Should().Be(3);
    }

    [Test]
    public void Apply_ReportsNoChangeWhenTheInventoryIsAlreadySorted()
    {
        var sword = new ItemEntity { Id = 11, Idx = 1 };
        var potion = new ItemEntity { Id = 10, Idx = 2 };
        var items = new[] { sword, potion };
        var keys = new[] { Key(1, 100, sword.Id), Key(5, 500, potion.Id) };

        InventoryArrange.Apply(items, keys).Should().BeFalse();
    }

    [Test]
    public void Apply_BreaksTiesOnItemIdSoRepeatedArrangesAreStable()
    {
        var second = new ItemEntity { Id = 20, Idx = 0 };
        var first = new ItemEntity { Id = 15, Idx = 1 };
        var items = new[] { second, first };
        var keys = new[] { Key(1, 100, second.Id), Key(1, 100, first.Id) };

        InventoryArrange.Apply(items, keys);

        items.Should().Equal(first, second);
    }

    [Test]
    public void EnsureContiguousIndices_NumbersALegacyBagWhereEveryIdxIsZero()
    {
        var first = new ItemEntity { Id = 1, Idx = 0 };
        var second = new ItemEntity { Id = 2, Idx = 0 };
        var third = new ItemEntity { Id = 3, Idx = 0 };

        InventoryArrange.EnsureContiguousIndices(new[] { first, second, third }).Should().BeTrue();

        first.Idx.Should().Be(1);
        second.Idx.Should().Be(2);
        third.Idx.Should().Be(3);
    }

    [Test]
    public void EnsureContiguousIndices_PutsAnItemWithoutAPlaceLastWhereTheClientShowsIt()
    {
        var unplaced = new ItemEntity { Id = 1, Idx = 0 };
        var placed = new ItemEntity { Id = 2, Idx = 1 };

        InventoryArrange.EnsureContiguousIndices(new[] { unplaced, placed }).Should().BeTrue();

        placed.Idx.Should().Be(1);
        unplaced.Idx.Should().Be(2);
    }

    [Test]
    public void EnsureContiguousIndices_KeepsAValidPermutationSoThePlayerArrangementSurvives()
    {
        var first = new ItemEntity { Id = 1, Idx = 3 };
        var second = new ItemEntity { Id = 2, Idx = 1 };
        var third = new ItemEntity { Id = 3, Idx = 2 };

        InventoryArrange.EnsureContiguousIndices(new[] { first, second, third }).Should().BeFalse();

        first.Idx.Should().Be(3);
        second.Idx.Should().Be(1);
        third.Idx.Should().Be(2);
    }

    [Test]
    public void EnsureContiguousIndices_RenumbersWhenIndicesLeaveHolesOrExceedTheBag()
    {
        var first = new ItemEntity { Id = 1, Idx = 7 };
        var second = new ItemEntity { Id = 2, Idx = -1 };

        InventoryArrange.EnsureContiguousIndices(new[] { first, second }).Should().BeTrue();

        first.Idx.Should().Be(1);
        second.Idx.Should().Be(2);
    }

    [Test]
    public void EnsureContiguousIndices_KeepsTheOrderOfTheBagWhenAnItemLeft()
    {
        var bag = new[] { 5, 1, 4, 2 }.Select((idx, i) => new ItemEntity { Id = i + 1, Idx = idx }).ToArray();

        InventoryArrange.EnsureContiguousIndices(bag).Should().BeTrue();

        bag.Select(item => item.Idx).Should().Equal(4, 1, 3, 2);
    }

    [Test]
    public void Apply_HandlesAnEmptyBag()
    {
        InventoryArrange.Apply(System.Array.Empty<ItemEntity>(), System.Array.Empty<ItemOrderKey>())
            .Should().BeFalse();
    }
}
