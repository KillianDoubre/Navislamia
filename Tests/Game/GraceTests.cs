using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// The Grace's state (314101, <c>EF_AMP_AND_INC_ITEM_CHANCE</c> 201) and what it feeds: the item chance of the drops, the
/// in-game EXP bonus, the active creature's share and the 1004 that tells the client (docs/plan-contenu-73.md, lot 1).
/// </summary>
[TestFixture]
public class GraceTests
{
    private static readonly decimal[] GraceValues =
        { 0.5m, 0m, 0.5m, 0m, 0.25m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m };

    [Test]
    public void The_state_adds_its_item_chance_in_points()
    {
        var templates = StateCatalog.BuildTemplates(new StateEffectFields(314101, StateCatalog.AmpAndIncItemChance, GraceValues));
        templates.Should().ContainSingle();
        templates[0].Resolve(1).Should().Be(new StatEffect(StatTarget.ItemChance, 50f, false),
            "fItemChance += (v0 + v1 x level) x 100");
    }

    [Test]
    public void The_in_game_bonus_and_the_creature_share_come_from_the_active_states()
    {
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.GetRule(314101)).Returns(new StateRule(314101, Array.Empty<int>(), 0, 0,
            StateCatalog.AmpAndIncItemChance, GraceValues));
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        InGameBonus.From(info, states).Should().Be(default(InGameBonus.Rates));
        lock (info.BuffLock) info.ActiveBuffs.Add(new ActiveBuff(1, 314101, 50401, 1, 0, uint.MaxValue));

        var rates = InGameBonus.From(info, states);

        rates.ExpMod.Should().Be(0.5m);
        rates.ActiveSummonExpAmp.Should().Be(0.25m);
    }

    [Test]
    public void The_in_game_bonus_is_a_share_of_the_gain_after_the_pc_bang_and_gets_its_line()
    {
        var reward = MonsterRewardBonuses.Apply(100, 10, 0, 5, 1m, false, 0m, out var lines, inGameRate: 0.5m);

        reward.Exp.Should().Be(150);
        reward.Jp.Should().Be(15);
        lines.Should().Equal(new BonusLine(MonsterRewardBonuses.BonusInGame, 50, 50, 5));

        MonsterRewardBonuses.Apply(100, 10, 0, 5, 1m, false, 0m, out lines, pcBangRate: 0.1m, inGameRate: 0.5m,
            pcBangMode: 1).Exp.Should().Be(165, "(100 + 10 PC bang) x (1 + 0.5)");
        lines.Should().Equal(new BonusLine(MonsterRewardBonuses.BonusPcBang, 10, 10, 1),
            new BonusLine(MonsterRewardBonuses.BonusInGame, 50, 55, 5));
    }

    [Test]
    public void The_bonus_frame_is_thirteen_bytes_and_twenty_per_line()
    {
        GameCharacterPackets.BuildBonusExpJp(7, Array.Empty<BonusLine>()).Should().BeNull("no bonus, no 1004");

        var frame = GameCharacterPackets.BuildBonusExpJp(7, new[]
        {
            new BonusLine(1, 100, 300, 30), new BonusLine(5, 50, 9_000_000_000, 4)
        });

        frame.Length.Should().Be(53);
        BinaryPrimitives.ReadUInt32LittleEndian(frame).Should().Be(53);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)).Should().Be((ushort)GamePackets.TM_SC_BONUS_EXP_JP);
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7)).Should().Be(7);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(11)).Should().Be(2);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(13)).Should().Be(1);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(17)).Should().Be(100);
        BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(21)).Should().Be(300);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(29)).Should().Be(30);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(33)).Should().Be(5);
        BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(41)).Should().Be(9_000_000_000);
    }

    [Test]
    public void The_item_chance_multiplies_every_drop_chance()
    {
        GroundItemService.ItemChanceFactor(0).Should().Be(1);
        GroundItemService.ItemChanceFactor(50).Should().Be(1.5, "the Grace's +50 makes every slot 1.5 times as likely");
        GroundItemService.ItemChanceFactor(-200).Should().Be(0);

        var entries = new[] { new DropEntry(100, 0.5, 1, 1) };
        var random = A.Fake<Random>();
        A.CallTo(() => random.NextDouble()).Returns(0.7);
        DropRoll.Roll(entries, random).Should().BeEmpty("0.7 misses a 0.5 chance");
        DropRoll.Roll(entries, random, GroundItemService.ItemChanceFactor(50)).Should().ContainSingle("0.7 hits 0.75");
    }
}
