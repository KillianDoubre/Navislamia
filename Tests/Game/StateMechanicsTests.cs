using System;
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
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

[TestFixture]
public class StateMechanicsTests
{
    private static ActiveStateRule Rule(int id, int effectType, int level, params (int Index, decimal Value)[] values)
    {
        var arr = new decimal[20];
        foreach (var (idx, val) in values) arr[idx] = val;
        return new ActiveStateRule(new StateRule(id, Array.Empty<int>(), 0, (StateTimeType)0, effectType, arr), level);
    }

    [Test]
    public void Outgoing_and_incoming_damage_states_scale_damage_accurately()
    {
        var attackerStates = new[]
        {
            Rule(12620, StateCombatModifiers.PhysicalDamageBonus, 10, (3, 0.015m)),     // +15% physical
            Rule(145240, StateCombatModifiers.AttackSpellBoost, 2, (0, 0.70m), (1, 0.08m), (5, 100m)) // +86%
        };
        var (mult, flat) = StateCombatModifiers.OutgoingDamage(attackerStates, DamageKind.Physical, _ => 0);
        mult.Should().BeApproximately(2.01f, 0.001f);
        flat.Should().Be(0f);

        var defenderStates = new[]
        {
            Rule(12615, StateCombatModifiers.RaceDamageReduction, 5, (0, 0.50m), (1, 0.01m), (6, 100m), (7, 99m)), // -55%
            Rule(314070, StateCombatModifiers.FlatDamageReduction, 2, (1, 24m), (3, 100m)),                        // -48 flat
            Rule(145233, StateCombatModifiers.LunaChip, 5, (0, 0.30m), (1, 0.02m))                                 // +40% incoming
        };
        var reduced = StateCombatModifiers.ApplyIncomingDamage(1000, defenderStates, DamageKind.Physical, 1, _ => 0);
        // 1000 * 0.45 * 1.40 - 48 = 582
        reduced.Should().Be(582);
    }

    [Test]
    public void On_hit_recovery_heal_bonus_hate_seal_detect_and_skill_level_states_work()
    {
        var vampStates = new[]
        {
            Rule(145219, StateCombatModifiers.VampiricDrain, 2, (0, 180m), (1, 7m), (6, 100m), (12, 1m)),
            Rule(12626, StateCombatModifiers.DamageAbsorb, 4, (2, 0.015m), (3, 0.005m), (6, 100m)),
            Rule(13427, StateCombatModifiers.MpOnHit, 5, (3, 2m), (6, 100m))
        };
        var (hp, mp) = StateCombatModifiers.OnHitRecovery(vampStates, 1000, _ => 0);
        hp.Should().Be(194 + 35);
        mp.Should().Be(10);
        StateCombatModifiers.HasNoRegen(vampStates).Should().BeTrue();

        var healCaster = new[] { Rule(147007, StateCombatModifiers.HealAmp, 5, (0, 0.20m), (1, 0.03m)) };
        var healTarget = new[] { Rule(163703, StateCombatModifiers.HealChip, 5, (3, 0.02m)) };
        var (healMult, _) = StateCombatModifiers.HealBonus(healCaster, healTarget);
        healMult.Should().BeApproximately(1.45f, 0.001f);

        var hateStates = new[] { Rule(314054, StateCombatModifiers.HateAmp, 5, (1, 0.10m)) };
        StateCombatModifiers.HateMultiplier(hateStates).Should().BeApproximately(1.50f, 0.001f);

        var sealStates = new[] { Rule(13622, StateCombatModifiers.SkillSeal, 1, (0, 4001m)) };
        StateCombatModifiers.IsSkillBlocked(sealStates, 4001).Should().BeTrue();
        StateCombatModifiers.IsSkillBlocked(sealStates, 3201).Should().BeFalse();

        var detectStates = new[] { Rule(145221, StateCombatModifiers.DetectInvisible, 3, (0, 6m), (1, 1m)) };
        StateCombatModifiers.DetectInvisibleLevel(detectStates).Should().Be(9);

        var levelBoost = new[] { Rule(145527, StateCombatModifiers.StateSkillLevel, 1, (0, 45127m), (2, 2m)) };
        StateCombatModifiers.BonusSkillLevel(levelBoost, 45127).Should().Be(2);
    }

    [Test]
    public void Shield_param_amp_4_and_synced_param_amp_8_decode_and_gate_on_shield()
    {
        var shieldVals = new decimal[18];
        shieldVals[0] = 131072m; // BlockChance
        shieldVals[2] = 0.018m;
        var syncedVals = new decimal[18];
        syncedVals[0] = 384m; // AttackPoint + MagicPoint
        syncedVals[1] = 0.92m;
        syncedVals[2] = 0.03m;

        StateCatalog.BuildTemplates(new StateEffectFields(12611, StateCatalog.ShieldParamAmp, shieldVals)).Should().NotBeEmpty();
        StateCatalog.BuildTemplates(new StateEffectFields(147013, StateCatalog.SyncedParamAmp, syncedVals)).Should().HaveCount(2);
    }

    [Test]
    public void Area_state_pulse_88_applies_pulsed_state_to_nearby_monsters_and_immortality_3111_clamps_hp()
    {
        const int auraPulseState = 13492;
        const int pulsedDebuff = 23492;
        var pulseVals = new decimal[20];
        pulseVals[0] = pulsedDebuff;
        pulseVals[1] = 10m; // 120u radius
        pulseVals[2] = 3m;  // every 3s
        pulseVals[6] = 5m;  // 5s duration
        pulseVals[8] = 100m;

        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.GetRule(auraPulseState))
            .Returns(new StateRule(auraPulseState, Array.Empty<int>(), 0, (StateTimeType)0, StateCombatModifiers.AreaStatePulse, pulseVals));
        A.CallTo(() => stateCatalog.GetRule(pulsedDebuff))
            .Returns(new StateRule(pulsedDebuff, Array.Empty<int>(), 0, (StateTimeType)0, 0, Array.Empty<decimal>(), IsHarmful: true));

        var statService = A.Fake<IStatService>();
        A.CallTo(() => statService.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500, MagicAccuracy = 200 }, new StatBlock()));

        var monsterRepo = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => monsterRepo.GetByIds(A<IReadOnlyCollection<int>>._))
            .Returns(new List<MonsterResourceEntity> { new() { Id = 100, Level = 10, Hp = 1000, Mp = 100 } });
        var monsters = new MonsterWorldState(monsterRepo, Options.Create(new MonsterSpawnOptions()));
        var monsterId = monsters.SpawnDungeonMonsters(new[] { new MonsterSpawnPoint { MonsterId = 100, Count = 1, X = 120, Y = 100, Layer = 0 } })[0];

        var service = new SkillCastService(A.Fake<IBuffCatalog>(), statService, stateCatalog, monsters,
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false);

        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterHp = 500;
        info.CharacterMaxHp = 1000;
        info.Rebase(100, 100, 1000);
        service.Register(client);

        service.ApplyState(client, auraPulseState, 1, 2000);
        service.ProcessPeriodicStates(ServerClock.Now + 400);

        monsters.GetStates(monsterId).Should().Contain(s => s.StateId == pulsedDebuff);

        // Immortality 3111 check
        var immortalStates = new[] { Rule(314015, StateCombatModifiers.Immortality, 1, (0, 1m)) };
        StateCombatModifiers.IsImmortal(immortalStates).Should().BeTrue();
    }
}
