using System;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>What the instance of a worn item gives beyond its resource: level, enhancement, stones and sets.</summary>
[TestFixture]
public class ItemGrowthTests
{
    private const int Sword = 101301;
    private const int Stone = 7001;
    private const int Plain = 5;

    private static readonly ItemGrowthCatalog Growth = new(new[]
    {
        // Rank 3 is worn from level 50, and each of its item levels recommends three more.
        new ItemEffectFields(Sword, ItemType.OnehandSword, new short[] { 11, 14, 96, 0 }, new decimal[] { 100, 5, 1, 0 },
            new decimal[] { 10, 9, 7, 0 }, null, null, null, Rank: 3),
        new ItemEffectFields(Stone, ItemType.Soulstone, null, null, null, new short[] { 30, 0, 0, 0 }, new decimal[] { 25, 0, 0, 0 },
            new decimal[4], MinLevel: 20, MaxLevel: 60),
        new ItemEffectFields(Plain, ItemType.Etc, null, null, null, new short[] { 30, 0, 0, 0 }, new decimal[] { 999, 0, 0, 0 },
            new decimal[4]),
    });

    private static decimal Sum(WornGrowth growth, StatTarget target) =>
        growth.Effects.Where(effect => effect.Target == target && !effect.IsPercent).Sum(effect => (decimal)effect.Value);

    [Test]
    public void A_level_adds_var2_to_the_attack_and_nothing_to_the_speed_or_the_masks()
    {
        Growth.Of(new WornItem(Sword, 1, 0), 60).Should().BeSameAs(WornGrowth.None);

        var grown = Growth.Of(new WornItem(Sword, 3, 0), 60);
        Sum(grown, StatTarget.AttackPointRight).Should().Be(20);
        Sum(grown, StatTarget.AttackSpeed).Should().Be(0);
        Sum(grown, StatTarget.Strength).Should().Be(0);
    }

    [Test]
    public void Below_the_recommended_level_only_a_share_of_the_growth_counts()
    {
        ItemLevelRules.RecommendedLevel(3, 5, 0).Should().Be(62);
        ItemLevelRules.Share(62, 3, 5, 0).Should().Be(1m);
        ItemLevelRules.Share(56, 3, 5, 0).Should().Be(1m - 0.5m * 0.75m);
        ItemLevelRules.Share(50, 3, 5, 0).Should().Be(0.25m);
        Sum(Growth.Of(new WornItem(Sword, 5, 0), 50), StatTarget.AttackPointRight).Should().Be(10);
    }

    [Test]
    public void Each_enhancement_band_adds_its_own_amount()
    {
        var slot = new[] { 11m, 1m, 10m, 100m, 1000m };
        new[] { 0, 1, 4, 5, 8, 12, 13, 20, 25 }.Select(level => ItemGrowthCatalog.EnhanceBonus(slot, level))
            .Should().Equal(0, 1, 4, 14, 44, 444, 1444, 8444, 8444);

        Sum(Growth.Of(new WornItem(Sword, 1, 6), 60), StatTarget.AttackPointRight).Should().BeApproximately(4 * 5.8m + 2 * 6.8m, 0.001m);
    }

    [Test]
    public void A_stone_gives_its_options_until_the_endurance_is_spent()
    {
        var sockets = new long[] { Stone, Stone, Plain, 0 };
        Sum(Growth.Of(new WornItem(Sword, 1, 0, sockets, 1), 55), StatTarget.MaxHp)
            .Should().Be(50, "two stones, and an item that is no stone gives nothing");
        Sum(Growth.Of(new WornItem(Sword, 1, 0, sockets, 0), 55), StatTarget.MaxHp).Should().Be(0);
        Sum(Growth.Of(new WornItem(Sword, 1, 0, sockets, 1), 61), StatTarget.MaxHp).Should().Be(0, "above the stone's own level");
    }

    [Test]
    public void A_set_counts_when_every_part_of_its_row_is_worn()
    {
        // 1111: parts 1 and 4 (mask 5) amplify, all of 1, 4 and 8 (mask 13) add 10 to every base stat.
        var parts = SetParts(1111);
        WornGrowth Worn(params int[] wanted) => Growth.OfSets(wanted.Select(part => new WornItem(parts[part], 1, 0)), 60);

        Worn(1).Should().BeSameAs(WornGrowth.None);
        Worn(1, 1, 1).Should().BeSameAs(WornGrowth.None, "the same part three times is one part");
        Worn(1, 4).Effects.Should().NotBeEmpty();
        Sum(Worn(1, 4), StatTarget.Strength).Should().Be(0);
        Sum(Worn(1, 4, 8), StatTarget.Strength).Should().Be(10);
    }

    [Test]
    public void A_piece_above_the_level_of_its_wearer_gives_nothing()
    {
        Growth.Counts(Sword, 49).Should().BeFalse("a level was lost since it was put on");
        Growth.Counts(Sword, 50).Should().BeTrue();
        Growth.Counts(123456, 1).Should().BeTrue();
    }

    private static System.Collections.Generic.Dictionary<int, int> SetParts(int set)
    {
        using var stream = typeof(ItemGrowthCatalog).Assembly.GetManifestResourceStream("Navislamia.ItemGrowth.json")!;
        using var json = System.Text.Json.JsonDocument.Parse(stream);
        return json.RootElement.GetProperty("SetItems").EnumerateArray().Where(entry => entry.GetProperty("Set").GetInt32() == set)
            .SelectMany(entry => entry.GetProperty("Items").EnumerateArray())
            .GroupBy(item => item[1].GetInt32()).ToDictionary(group => group.Key, group => group.First()[0].GetInt32());
    }
}
