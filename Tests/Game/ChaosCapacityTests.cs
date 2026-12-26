#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>StructPlayer::onItemWearEffect, MAX_CHAOS: var1 + var2 × (level + 10 × enhance).</summary>
[TestFixture]
public class ChaosCapacityTests
{
    private const int Necklace = 403100;

    /// <summary>The real row of necklace 403100: opt 16 (12), opt 27 (0, 500).</summary>
    private static ItemStatCatalog Catalog()
    {
        var repository = A.Fake<IItemResourceRepository>();
        A.CallTo(() => repository.GetEffectFields()).Returns(new[]
        {
            new ItemEffectFields(Necklace, ItemType.Etc, new short[4], new decimal[4], new decimal[4],
                new short[] { 16, 27, 0, 0 }, new decimal[] { 12, 0, 0, 0 }, new decimal[] { 0, 500, 0, 0 })
        });
        return new ItemStatCatalog(repository);
    }

    private static StatService Stats()
    {
        var passives = A.Fake<ISkillPassiveCatalog>();
        A.CallTo(() => passives.Resolve(A<int>._, A<int>._, A<ItemType?>._, A<bool>._)).Returns(Array.Empty<StatEffect>());
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.Resolve(A<int>._, A<int>._)).Returns(Array.Empty<StatEffect>());
        return new StatService(StatCatalogTestFactory.Create(), Catalog(), passives, states);
    }

    private static CharacterEntity Wearing(params ItemEntity[] items) => new()
    {
        Race = 4, Lv = 5, CurrentJob = (Job)StatCatalogTestFactory.KnownJob, PreviousJobs = new Job[3], JobLvs = new int[3],
        Items = items.ToList()
    };

    private static ItemEntity Item(uint level, uint enhance, ItemWearType wear = ItemWearType.Armulet, ItemFlag flag = 0) =>
        new() { ItemResourceId = Necklace, Level = level, Enhance = enhance, WearInfo = wear, Flag = flag };

    [TestCase(1u, 0u, 500)]
    [TestCase(1u, 1u, 5500)]
    [TestCase(10u, 0u, 5000)]
    // Client 7.3, string 23620137: "by 5,000, up to a maximum of 50,000" on a level 10 chaos stone.
    [TestCase(10u, 9u, 50000)]
    // A row older than item levels holds 0: no official item is below level 1.
    [TestCase(0u, 0u, 500)]
    public void A_worn_necklace_stores_lak_by_level_and_enhance(uint level, uint enhance, int capacity)
    {
        Stats().Compute(Wearing(Item(level, enhance))).Total.MaxChaos.Should().Be(capacity);
    }

    [Test]
    public void A_necklace_in_the_bag_or_without_its_chaos_stone_stores_nothing()
    {
        Stats().Compute(Wearing(Item(10, 0, ItemWearType.None))).Total.MaxChaos.Should().Be(0);
        Stats().Compute(Wearing(Item(10, 0, flag: (ItemFlag)(1 << (int)ItemFlag.NonChaosStone)))).Total.MaxChaos.Should().Be(0);
    }

    [Test]
    public void An_item_without_any_flag_is_not_one_without_a_chaos_stone()
    {
        Stats().Compute(Wearing(Item(10, 0, flag: ItemFlag.None))).Total.MaxChaos.Should().Be(5000, "None is -1: every bit reads as set");
    }

    [Test]
    public void The_session_keeps_the_capacity_after_an_equip()
    {
        var stats = Stats();
        var info = new ConnectionInfo { CharacterJob = StatCatalogTestFactory.KnownJob, CharacterLevel = 5 };
        stats.Seed(info, Wearing(Item(2, 1)));
        stats.Compute(info).Total.MaxChaos.Should().Be(6000);
    }

    [Test]
    public void A_stat_refresh_tells_the_client_the_new_capacity()
    {
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 42; info.CharacterJob = StatCatalogTestFactory.KnownJob; info.CharacterLevel = 5;

        EquipmentStatRefresh.Send(client, Stats(), new List<ItemEntity> { Item(1, 1) });

        connection.Sent.Should().ContainEquivalentOf(GameStatPackets.BuildProperty(42, "max_chaos", 5500));
    }
}
