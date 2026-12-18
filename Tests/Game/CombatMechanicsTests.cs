using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>
/// Double attack, dual wield, bow, additional damage, mana shield and reflection.
/// </summary>
[TestFixture]
public class CombatMechanicsTests
{
    private static ActiveStateRule State(int effect, int level, params (int Index, decimal Value)[] values)
    {
        var all = new decimal[20];
        foreach (var (index, value) in values)
        {
            all[index] = value;
        }

        return new ActiveStateRule(new StateRule(1, Array.Empty<int>(), 0, 0, effect, all), level);
    }

    [Test]
    public void Double_attack_sums_its_states_for_the_weapon_they_name()
    {
        var swords = State(AttackMechanics.DoubleAttackEffect, 2, (0, 5m), (1, 2.5m), (8, 101m));
        var any = State(AttackMechanics.DoubleAttackEffect, 1, (0, 10m), (8, 99m));

        AttackMechanics.DoubleAttackRatio(new[] { swords, any }, ItemType.OnehandSword).Should().Be(20f);
        AttackMechanics.DoubleAttackRatio(new[] { swords, any }, ItemType.Dagger).Should().Be(10f);
        AttackMechanics.DoubleAttackRatio(new[] { swords, any }, null).Should().Be(0f, "bare hands");
    }

    [Test]
    public void Two_weapons_and_a_double_attack_make_up_to_four_hits()
    {
        AttackMechanics.HitCount(false, false).Should().Be(1);
        AttackMechanics.HitCount(true, false).Should().Be(2);
        AttackMechanics.HitCount(true, true).Should().Be(4);
        AttackMechanics.IsDualWield(ItemType.OnehandSword, ItemType.Dagger).Should().BeTrue();
        AttackMechanics.IsDualWield(ItemType.LightBow, null).Should().BeFalse("an archer's shield slot holds arrows");
    }

    [Test]
    public void The_attack_flag_is_the_last_that_applies()
    {
        AttackMechanics.AttackFlag(true, false, ItemType.OnehandSword).Should().Be(AttackMechanics.FlagDoubleAttack);
        AttackMechanics.AttackFlag(true, true, ItemType.OnehandSword).Should().Be(AttackMechanics.FlagDoubleWeapon);
        AttackMechanics.AttackFlag(false, false, ItemType.HeavyBow).Should().Be(AttackMechanics.FlagUsingBow);
        AttackMechanics.AttackFlag(false, false, ItemType.Crossbow).Should().Be(AttackMechanics.FlagUsingCrossBow);
    }

    [Test]
    public void The_left_hand_swaps_its_own_weapon_for_the_right_one()
    {
        var calc = new StatCalculator(StatCatalogTestFactory.Create());
        var rightOnly = calc.Compute(new StatCalculatorInput(StatCatalogTestFactory.KnownJob,
            new[] { (StatCatalogTestFactory.KnownJob, 10) }, 50,
            new[] { new StatEffect(StatTarget.AttackPointRight, 100f, false), new StatEffect(StatTarget.AccuracyRight, 10f, false) })).Total;
        var dual = calc.Compute(new StatCalculatorInput(StatCatalogTestFactory.KnownJob,
            new[] { (StatCatalogTestFactory.KnownJob, 10) }, 50,
            new[] { new StatEffect(StatTarget.AttackPointRight, 100f, false), new StatEffect(StatTarget.AccuracyRight, 10f, false) },
            DualWieldMastery: 10,
            LeftHandDelta: new WeaponContribution(-40f, -10f, 0f))).Total;

        dual.AttackPointRight.Should().BeApproximately(rightOnly.AttackPointRight, 0.01f);
        dual.AttackPointLeft.Should().BeApproximately((rightOnly.AttackPointRight - 40f) * 0.64f, 0.01f);
        dual.AccuracyLeft.Should().BeApproximately((rightOnly.AccuracyRight - 10f) * 0.99f, 0.01f);
    }

    [Test]
    public void Additional_damage_picks_melee_or_ranged_and_adds_flat_or_a_share()
    {
        var melee = State(AttackMechanics.AdditionalDamageOnAttack, 2, (0, 10m), (1, 5m), (6, 30m), (8, 1m), (11, 0m));
        var both = State(AttackMechanics.AmpAdditionalDamageOnAttack, 1, (0, 0.1m), (6, 100m), (11, 99m));

        var forMelee = AttackMechanics.AdditionalDamages(new[] { melee, both }, false);
        forMelee.Should().HaveCount(2);
        forMelee[0].Should().Be(new AdditionalDamage(30, 1, 20f, 0f));
        AttackMechanics.AdditionalAmount(forMelee[1], 250).Should().Be(25);
        AttackMechanics.AdditionalDamages(new[] { melee, both }, true).Should().ContainSingle("only the 99 one is ranged");
    }

    [Test]
    public void A_mana_shield_takes_its_share_within_the_mp_left()
    {
        var shield = State(AttackMechanics.ManaShield, 1, (0, 0.3m), (1, 0.1m), (4, 1m));

        AttackMechanics.ManaShieldRatio(new[] { shield }, false).Should().BeApproximately(0.4f, 0.0001f);
        AttackMechanics.ManaShieldRatio(new[] { shield }, true).Should().Be(0f, "a physical shield");
        AttackMechanics.ManaShieldAbsorb(100, 0.4f, 1000).Should().Be(40);
        AttackMechanics.ManaShieldAbsorb(100, 0.4f, 15).Should().Be(15);
    }

    [Test]
    public void A_reflection_sends_a_flat_amount_or_a_share_back()
    {
        var share = State(AttackMechanics.DamageReflectPercent, 1, (0, 0.2m), (2, 0.5m), (6, 100m));
        var flat = State(AttackMechanics.DamageReflect, 3, (0, 10m), (1, 5m), (6, 50m));

        var reflects = AttackMechanics.Reflects(new[] { share, flat });
        AttackMechanics.ReflectAmount(reflects[0], 200, false).Should().Be(40);
        AttackMechanics.ReflectAmount(reflects[0], 200, true).Should().Be(100);
        AttackMechanics.ReflectAmount(reflects[1], 200, false).Should().Be(25);
        reflects[1].Ratio.Should().Be(50);
    }

    [Test]
    public void A_swing_of_several_hits_lays_out_one_attack_info_each()
    {
        var hits = new[]
        {
            new AttackHit(120, 8, 880, 40, new[] { 0, 20, 0, 0, 0, 0, 0 }),
            new AttackHit(60, 0, 820, 40)
        };

        var packet = GameAttackPackets.BuildAttackEvent(1, 2, 1150, 1150, GameAttackPackets.ActionAttack,
            AttackMechanics.FlagDoubleWeapon, hits, 500, 75);

        packet.Length.Should().Be(7 + 15 + 61 * 2);
        packet[20].Should().Be(AttackMechanics.FlagDoubleWeapon);
        packet[21].Should().Be(2);
        var first = packet.AsSpan(22);
        BinaryPrimitives.ReadInt32LittleEndian(first).Should().Be(120);
        first[8].Should().Be(8);
        BinaryPrimitives.ReadInt32LittleEndian(first.Slice(9 + 4)).Should().Be(20, "fire's share");
        BinaryPrimitives.ReadInt32LittleEndian(first.Slice(37)).Should().Be(880);
        BinaryPrimitives.ReadInt32LittleEndian(first.Slice(41)).Should().Be(40, "target_mp");
        BinaryPrimitives.ReadInt32LittleEndian(first.Slice(57)).Should().Be(75, "attacker_mp");
        BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(22 + 61 + 37)).Should().Be(820);
        BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(22 + 61 + 57)).Should().Be(75, "every hit carries the attacker's MP");
    }

    [Test]
    public void An_aiming_bow_sends_no_hit()
    {
        var packet = GameAttackPackets.BuildAttackEvent(1, 2, 920, 920, AttackMechanics.ActionAiming,
            AttackMechanics.FlagUsingBow, Array.Empty<AttackHit>(), 500, 75);

        packet.Length.Should().Be(22);
        packet[19].Should().Be(AttackMechanics.ActionAiming);
        packet[21].Should().Be(0);
    }

    // ---- the damage a player takes ----

    private static (CombatService Combat, GameClient Client, ConnectionInfo Info, long MonsterId) Defender(
        StateRule rule, int stateLevel, float fireResistance = 0, StatBlock playerStats = null)
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetByIds(A<IReadOnlyCollection<int>>._))
            .Returns(new[] { new MonsterResourceEntity { Id = 2101, Level = 1, Hp = 5000 } });
        var world = new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
        {
            Spawns = { new MonsterSpawnPoint { MonsterId = 2101, X = 0, Y = 0, Count = 1, Radius = 0 } }
        }));
        var monsterId = world.WithinRange(0, 0, 100).Single().InstanceId;

        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.GetRule(77)).Returns(rule);
        A.CallTo(() => states.Resolve(88, 1)).Returns(new[] { new StatEffect(StatTarget.FireResistance, fireResistance, false) });
        world.AddState(monsterId, 88, 0, 1, 0, uint.MaxValue);
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._)).Returns(new CharacterStatResult(playerStats ?? new StatBlock(), new StatBlock()));
        var random = A.Fake<ICombatRandom>();
        A.CallTo(() => random.Next(A<int>._)).Returns(0);
        var combat = new CombatService(world, A.Fake<IMonsterSpawnService>(), A.Fake<ILevelingService>(),
            A.Fake<IGroundItemService>(), A.Fake<IRateService>(), stats, states,
            A.Fake<Navislamia.Game.Services.Party.IPartyService>(), random: random, runTicks: false);

        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHp = 1000;
        info.CharacterMp = 100;
        lock (info.BuffLock)
        {
            info.ActiveBuffs.Add(new ActiveBuff(1, 77, 0, stateLevel, 0, uint.MaxValue - 1));
        }

        lock (info.MonsterVisibilityLock)
        {
            info.SpawnedMonsters[monsterId] = 0x40000001;
        }

        return (combat, client, info, monsterId);
    }

    [Test]
    public void The_mana_shield_takes_part_of_a_monster_hit_from_the_mp()
    {
        var values = new decimal[20];
        values[0] = 0.5m;
        values[4] = 99m;
        var (combat, client, info, monsterId) = Defender(new StateRule(77, Array.Empty<int>(), 0, 0,
            AttackMechanics.ManaShield, values), 1);

        combat.DamagePlayer(client, 300, monsterId, false).Should().Be(800, "the 100 MP absorb 100 of the 300");

        info.CharacterMp.Should().Be(0, "150 to absorb, 100 held");
    }

    [Test]
    public void A_reflection_hurts_the_monster_that_struck()
    {
        var values = new decimal[20];
        values[0] = 0.5m;
        values[6] = 100m;
        var (combat, client, _, monsterId) = Defender(new StateRule(77, Array.Empty<int>(), 0, 0,
            AttackMechanics.DamageReflectPercent, values), 1);
        var world = (MonsterWorldState)typeof(CombatService).GetField("_worldState",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(combat);
        var before = world!.GetHp(monsterId);

        combat.DamagePlayer(client, 200, monsterId, false);

        world.GetHp(monsterId).Should().Be(before - 100);
    }

    // 300 fire points absorb the reflected fire whole under the official integer division (CombatFormulas.ResistedDamage).
    [TestCase(1, 0)] [TestCase(2, 100)]
    public void Reflected_damage_uses_the_attacking_monsters_resistance_to_the_reflected_element(int element, int expected)
    {
        var values = new decimal[20]; values[0] = 100; values[6] = 100; values[8] = element;
        var (combat, client, _, monsterId) = Defender(new StateRule(77, Array.Empty<int>(), 0, 0,
            AttackMechanics.DamageReflect, values), 1, fireResistance: 300);
        var world = (MonsterWorldState)typeof(CombatService).GetField("_worldState",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(combat);
        var before = world.GetHp(monsterId);
        combat.DamagePlayer(client, 200, monsterId, false);
        world.GetHp(monsterId).Should().Be(before - expected);
    }

    // Under 300 points the official integer division leaves the extra damage whole; 300 absorbs it.
    [TestCase(150, 120)] [TestCase(300, 0)]
    public void Auto_attack_reports_only_the_additional_damage_that_survived_resistance(float resistance, int extra)
    {
        var values = new decimal[20]; values[0] = 120; values[6] = 100; values[8] = 1; values[11] = 99;
        var (combat, client, info, monsterId) = Defender(new StateRule(77, Array.Empty<int>(), 0, 0,
            AttackMechanics.AdditionalDamageOnAttack, values), 1, resistance,
            new StatBlock { AttackPointRight = 100, AttackSpeed = 100, AttackRange = 50 });
        var world = (MonsterWorldState)typeof(CombatService).GetField("_worldState",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(combat);
        var before = world.GetHp(monsterId);
        var ordinary = combat.RollHit(client, monsterId, 100, DamageKind.Physical, 0, 0).Damage;
        combat.StartAttack(client, 0x40000001);
        typeof(CombatService).GetMethod("Tick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(combat, new object[] { DateTime.UtcNow.AddMilliseconds(1) });
        var connection = (StorageTestHarness.FrameConnection)client.Connection;
        var frame = connection.Sent.Single(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 101 && f.Length > 22);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(22)).Should().Be(ordinary + extra);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(35)).Should().Be(extra, "fire's share on the wire");
        world.GetHp(monsterId).Should().Be(before - ordinary - extra);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(59)).Should().Be(world.GetHp(monsterId));
        combat.StopAttack(client);
    }

    // ---- the arrow refusal of onAttackRequest (case A) ----

    private static StateRule NoStateRule => new(77, Array.Empty<int>(), 0, 0, 0, new decimal[20]);

    private static int Sessions(CombatService combat) => ((System.Collections.IDictionary)typeof(CombatService)
        .GetField("_sessions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .GetValue(combat)!).Count;

    private static List<byte[]> CantAttackFrames(GameClient client) =>
        ((StorageTestHarness.FrameConnection)client.Connection).Sent
            .Where(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 102).ToList();

    [TestCase(true)]
    [TestCase(false)]
    public void A_ranged_weapon_without_an_arrow_is_refused_with_not_enough_bullet(bool emptyReserve)
    {
        var (combat, client, info, _) = Defender(NoStateRule, 0);
        info.CharacterHandle = 0x11223344;
        info.EquippedWeapon = ItemType.Crossbow;
        info.LeftHand = emptyReserve ? new LeftHandItem(7, 1201, null, 0, Array.Empty<StatEffect>()) : null;

        combat.StartAttack(client, 0x40000001);

        Sessions(combat).Should().Be(0, "the arrow refusal opens no attack session");
        var frame = CantAttackFrames(client).Should().ContainSingle().Subject;
        frame.Length.Should().Be(19);
        BinaryPrimitives.ReadUInt32LittleEndian(frame).Should().Be(19);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)).Should().Be(102);
        frame[6].Should().Be(StorageTestHarness.Checksum(frame));
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7)).Should().Be(0x11223344);
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(11)).Should().Be(0x40000001);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(15)).Should()
            .Be((int)Navislamia.Game.Network.Packets.ResultCode.NotEnoughBullet,
                "NOT_ENOUGH_BULLET (32), the only 102 code the 7.3 client turns into its own message");
    }

    [TestCase(ItemType.LightBow, true)]
    [TestCase(ItemType.HeavyBow, true)]
    [TestCase(ItemType.Crossbow, true)]
    [TestCase(ItemType.OnehandSword, false)]
    public void A_ranged_weapon_with_an_arrow_and_any_melee_weapon_open_the_attack(ItemType weapon, bool arrows)
    {
        var (combat, client, info, _) = Defender(NoStateRule, 0);
        info.EquippedWeapon = weapon;
        info.LeftHand = arrows ? new LeftHandItem(7, 1201, null, 3, Array.Empty<StatEffect>()) : null;

        combat.StartAttack(client, 0x40000001);

        CantAttackFrames(client).Should().BeEmpty();
        Sessions(combat).Should().Be(1);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_refused_target_keeps_its_own_code_with_an_empty_quiver(bool deadMonster)
    {
        var (combat, client, info, monsterId) = Defender(NoStateRule, 0);
        info.CharacterHandle = 0x11223344;
        info.EquippedWeapon = ItemType.LightBow;
        info.LeftHand = null;
        var world = (MonsterWorldState)typeof(CombatService).GetField("_worldState",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(combat)!;
        if (deadMonster)
        {
            world.ApplyDamage(monsterId, int.MaxValue);
        }

        combat.StartAttack(client, deadMonster ? 0x40000001u : 0x40000099u);

        Sessions(combat).Should().Be(0);
        var frame = CantAttackFrames(client).Should().ContainSingle().Subject;
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(15)).Should()
            .Be(deadMonster ? 5 : 1, "the target's refusal comes first: NOT_ACTABLE for the dead, NOT_EXIST for the unknown");
    }

    [Test]
    public void The_arrow_refusal_of_a_live_session_is_sent_without_ending_it()
    {
        var (combat, client, info, _) = Defender(NoStateRule, 0);
        info.EquippedWeapon = ItemType.LightBow;
        info.LeftHand = new LeftHandItem(7, 1201, null, 1, Array.Empty<StatEffect>());
        combat.StartAttack(client, 0x40000001);
        Sessions(combat).Should().Be(1);

        info.LeftHand = null;
        combat.StartAttack(client, 0x40000001);

        var frame = CantAttackFrames(client).Should().ContainSingle().Subject;
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(15)).Should().Be(32);
        Sessions(combat).Should().Be(1, "step 6 sends the refusal instead of an EndAttack");
    }

    // ---- IsAttackable, the last step of onAttackRequest (case B) ----

    private static decimal[] Values(params decimal[] head)
    {
        var values = new decimal[20];
        head.CopyTo(values, 0);
        return values;
    }

    [TestCase(82, 1, 0, true, TestName = "EF_MEZZ value_0: no action at all")]
    [TestCase(82, 0, 1, true, TestName = "EF_MEZZ value_2: no attack")]
    [TestCase(82, 0, 0, false, TestName = "EF_MEZZ movement only: the attack stays")]
    [TestCase(104, 0, 1, true, TestName = "EF_TRANSFORMATION value_2: no normal attack")]
    public void A_state_that_forbids_the_attack_is_answered_access_denied(int effectType, int value0, int value2,
        bool refused)
    {
        var (combat, client, info, _) = Defender(new StateRule(77, Array.Empty<int>(), 0, 0, effectType,
            Values(value0, 0, value2)), 1);
        info.CharacterHandle = 0x11223344;
        // A permanent state: the harness's uint.MaxValue - 1 reads as already over in wrapping tick arithmetic.
        lock (info.BuffLock) { info.ActiveBuffs.Clear(); info.ActiveBuffs.Add(new ActiveBuff(1, 77, 0, 1, 0, uint.MaxValue)); }

        combat.StartAttack(client, 0x40000001);

        if (!refused)
        {
            CantAttackFrames(client).Should().BeEmpty();
            Sessions(combat).Should().Be(1);
            return;
        }

        Sessions(combat).Should().Be(0);
        var frame = CantAttackFrames(client).Should().ContainSingle().Subject;
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(15)).Should()
            .Be((int)Navislamia.Game.Network.Packets.ResultCode.AccessDenied, "IsAttackable is false: ACCESS_DENIED (6)");
    }

    [Test]
    public void Stun_riding_and_the_listed_misc_states_refuse_and_an_unlisted_one_does_not()
    {
        var (combat, client, info, _) = Defender(NoStateRule, 0);
        lock (info.BuffLock) info.ActiveBuffs.Add(new ActiveBuff(2, 6006, 0, 1, 0, uint.MaxValue));
        combat.StartAttack(client, 0x40000001);
        BinaryPrimitives.ReadInt32LittleEndian(CantAttackFrames(client).Single().AsSpan(15)).Should().Be(6, "stun");

        lock (info.BuffLock) info.ActiveBuffs.RemoveAll(b => b.StateId == 6006);
        info.RideHandle = 0x50000001;
        combat.StartAttack(client, 0x40000001);
        BinaryPrimitives.ReadInt32LittleEndian(CantAttackFrames(client).Last().AsSpan(15)).Should().Be(6, "riding");

        info.RideHandle = 0;
        combat.StartAttack(client, 0x40000001);
        Sessions(combat).Should().Be(1, "state 77 is EF_MISC but not one of the listed codes");

        AttackMechanics.BlocksAttack(6008, 0, Values()).Should().BeTrue("fear clears IsActable");
        AttackMechanics.BlocksAttack(6008, 82, Values()).Should().BeFalse("the code list is EF_MISC's switch only");
    }

    [Test]
    public void A_sitting_player_stands_up_and_attacks()
    {
        var (combat, client, info, _) = Defender(NoStateRule, 0);
        info.IsSitting = true;

        combat.StartAttack(client, 0x40000001);

        info.IsSitting.Should().BeFalse("onAttackRequest: StandUp then BroadcastStatusMessage");
        ((StorageTestHarness.FrameConnection)client.Connection).Sent
            .Any(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 500).Should().BeTrue();
        Sessions(combat).Should().Be(1);
    }
}
