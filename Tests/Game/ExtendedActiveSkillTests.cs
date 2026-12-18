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
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

[TestFixture]
public class ExtendedActiveSkillTests
{
    private static (SkillCastService Service, MonsterWorldState Monsters, ICombatService Combat, IStateCatalog States, ICreatureService Creatures, GameClient Client, ConnectionInfo Info, long Monster1, long Monster2) BuildHarness(
        params CastableBuffFields[] skills)
    {
        var buffCatalog = A.Fake<IBuffCatalog>();
        foreach (var s in skills)
        {
            var local = s;
            CastableBuffFields ignored;
            A.CallTo(() => buffCatalog.TryGet(local.SkillId, out ignored))
                .Returns(true)
                .AssignsOutAndRefParameters(local);
        }

        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.Exists(A<int>._)).Returns(true);
        A.CallTo(() => stateCatalog.GetRule(A<int>._))
            .ReturnsLazily((int id) => new StateRule(id, Array.Empty<int>(), 0, (StateTimeType)0, 0, Array.Empty<decimal>(),
                IsHarmful: id is 6006 or 6008 or 6009 or 12662 or 311006 or 311007));

        var statService = A.Fake<IStatService>();
        A.CallTo(() => statService.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock
            {
                MaxHp = 1000, MaxMp = 500, AttackPointRight = 200, MagicPoint = 200,
                MagicAccuracy = 200, AttackRange = 100
            }, new StatBlock()));

        var monsterRepo = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => monsterRepo.GetByIds(A<IReadOnlyCollection<int>>._))
            .Returns(new List<MonsterResourceEntity>
            {
                new() { Id = 100, Level = 10, Hp = 5000, Mp = 500, Size = 1m, Scale = 1m }
            });
        var monsters = new MonsterWorldState(monsterRepo, Options.Create(new MonsterSpawnOptions()));
        var spawned = monsters.SpawnDungeonMonsters(new[]
        {
            new MonsterSpawnPoint { MonsterId = 100, Count = 1, X = 150, Y = 100, Layer = 0 },
            new MonsterSpawnPoint { MonsterId = 100, Count = 1, X = 175, Y = 100, Layer = 0 }
        });

        var combat = A.Fake<ICombatService>();
        A.CallTo(() => combat.RollHit(A<GameClient>._, A<long>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._, A<int>._))
            .ReturnsLazily((GameClient _, long _, float dmg, DamageKind _, int _, int _, int _) => new HitResult(Math.Max(1, (int)dmg), HitFlags.None));
        A.CallTo(() => combat.RollHit(A<GameClient>._, A<long>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._))
            .ReturnsLazily((GameClient _, long _, float dmg, DamageKind _, int _, int _) => new HitResult(Math.Max(1, (int)dmg), HitFlags.None));
        A.CallTo(() => combat.ApplyDamage(A<GameClient>._, A<long>._, A<uint>._, A<int>._, A<int>._))
            .ReturnsLazily((GameClient c, long id, uint _, int dmg, int hate) =>
            {
                if (hate > 0) monsters.AddHate(id, c, hate);
                return monsters.ApplyDamage(id, dmg, c);
            });
        A.CallTo(() => combat.GetMonsterStats(A<long>._))
            .Returns(new StatBlock { MaxHp = 5000, MaxMp = 500, MagicAvoid = 0 });

        var creatures = A.Fake<ICreatureService>();
        var service = new SkillCastService(buffCatalog, statService, stateCatalog, monsters, combat,
            A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), creatures: creatures, runTicks: false);

        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterName = "Hero";
        info.CharacterLevel = 150;
        info.CharacterHp = 500;
        info.CharacterMaxHp = 1000;
        info.CharacterMp = 400;
        info.Rebase(100, 100, ServerClock.Now);
        info.SpawnedMonsters[spawned[0]] = 1001;
        info.SpawnedMonsters[spawned[1]] = 1002;
        foreach (var s in skills) info.LearnedSkills[s.SkillId] = 5;
        service.Register(client);

        return (service, monsters, combat, stateCatalog, creatures, client, info, spawned[0], spawned[1]);
    }

    [Test]
    public void Charge_and_knockback_and_drain_attacks_apply_secondary_effects()
    {
        var chargeVars = new decimal[20];
        chargeVars[1] = 50m; chargeVars[2] = 10m;
        var charge = new CastableBuffFields(7009, SkillCastKind.PhysicalAttack, 6006, 0, chargeVars,
            5m, 0, 1, 0, 10, 0, 0, 0, 0, 0, 0, 1, EffectType: 151, Target: 1, RequiredTarget: 1, CastRange: 30, IsHarmful: true, ProbabilityOnHit: 100);

        var drainVars = new decimal[20];
        drainVars[0] = 1m; drainVars[5] = 0.5m;
        var drain = new CastableBuffFields(2022, SkillCastKind.PhysicalAttack, 0, 0, drainVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 30002, Target: 6, RequiredTarget: 1, CastRange: 30, IsHarmful: true);

        var knockVars = new decimal[20];
        knockVars[0] = 1m; knockVars[4] = 10m; knockVars[5] = 3m; knockVars[6] = 4m; knockVars[8] = 2m;
        var knock = new CastableBuffFields(2677, SkillCastKind.PhysicalAttack, 0, 0, knockVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 30008, Target: 2, RequiredTarget: 1, CastRange: 30, IsHarmful: true);

        var (service, monsters, _, _, _, client, info, m1, _) = BuildHarness(charge, drain, knock);

        // Charge moves caster close to monster (150, 100) and applies stun 6006.
        service.Cast(client, new GameActionPackets.SkillRequest(7009, 1, 1001, 150, 100, 0, 0, 1));
        info.PositionAt(ServerClock.Now).X.Should().BeGreaterThan(120f);
        monsters.GetStates(m1).Should().Contain(s => s.StateId == 6006);

        // Drain restores caster HP on hit.
        var hpBefore = info.CharacterHp;
        service.Cast(client, new GameActionPackets.SkillRequest(2022, 1, 1001, 150, 100, 0, 0, 1));
        info.CharacterHp.Should().BeGreaterThan(hpBefore);

        // Knockback pushes monster away from caster.
        var mxBefore = monsters.GetPosition(m1).X;
        service.Cast(client, new GameActionPackets.SkillRequest(2677, 1, 1001, 150, 100, 0, 0, 1));
        monsters.GetPosition(m1).X.Should().BeGreaterThan(mxBefore);
    }

    [Test]
    public void Chain_damage_hits_multiple_targets_with_hop_decay()
    {
        var vars = new decimal[20];
        vars[0] = 2m; vars[4] = 3m; vars[6] = -0.2m; vars[9] = 10m;
        var chain = new CastableBuffFields(31312, SkillCastKind.MagicAttack, 0, 0, vars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 32062, Target: 1, RequiredTarget: 1, CastRange: 30, IsHarmful: true);

        var (service, monsters, _, _, _, client, _, m1, m2) = BuildHarness(chain);
        service.Cast(client, new GameActionPackets.SkillRequest(31312, 1, 1001, 150, 100, 0, 0, 1));

        var dmg1 = 5000 - monsters.GetHp(m1);
        var dmg2 = 5000 - monsters.GetHp(m2);
        dmg1.Should().BeGreaterThan(0);
        dmg2.Should().BeGreaterThan(0);
        dmg2.Should().BeLessThan(dmg1);
    }

    [Test]
    public void Compound_buff_313_and_multi_debuff_311_and_area_debuff_302_apply_all_states()
    {
        var buffVars = new decimal[20];
        buffVars[0] = 314078; buffVars[1] = 314079; buffVars[2] = 314080; buffVars[3] = 314081; buffVars[4] = 314082;
        var buff313 = new CastableBuffFields(21420, SkillCastKind.Buff, 314077, 0, buffVars,
            60m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 313, Target: 51, ValidRange: 30, UseOnSelf: true, UseOnParty: true, UseOnCharacter: true);

        var debuff311Vars = new decimal[20];
        debuff311Vars[0] = 311007; debuff311Vars[5] = 311006;
        var debuff311 = new CastableBuffFields(21308, SkillCastKind.Debuff, 0, 0, debuff311Vars,
            20m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 311, Target: 1, RequiredTarget: 1, CastRange: 30, IsHarmful: true, ProbabilityOnHit: 100);

        var areaDebuff = new CastableBuffFields(3020, SkillCastKind.Debuff, 6008, 0, new decimal[20],
            20m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 302, Target: 2, RequiredTarget: 1, CastRange: 30, ValidRange: 10, IsHarmful: true, ProbabilityOnHit: 100);

        var (service, monsters, _, _, _, client, info, m1, m2) = BuildHarness(buff313, debuff311, areaDebuff);

        service.Cast(client, new GameActionPackets.SkillRequest(21420, 1, 1, 100, 100, 0, 0, 1));
        info.ActiveBuffs.Select(b => b.StateId).Should().Contain(new[] { 314077, 314078, 314079, 314080, 314081, 314082 });

        service.Cast(client, new GameActionPackets.SkillRequest(21308, 1, 1001, 150, 100, 0, 0, 1));
        monsters.GetStates(m1).Select(s => s.StateId).Should().Contain(new[] { 311007, 311006 });

        service.Cast(client, new GameActionPackets.SkillRequest(3020, 1, 1001, 150, 100, 0, 0, 1));
        monsters.GetStates(m1).Should().Contain(s => s.StateId == 6008);
        monsters.GetStates(m2).Should().Contain(s => s.StateId == 6008);
    }

    [Test]
    public void Traps_and_hate_and_dispels_and_extended_heals_work()
    {
        var trapVars = new decimal[20];
        trapVars[0] = 10m; trapVars[1] = 400m; trapVars[2] = 30m; trapVars[3] = 60m; trapVars[5] = 10m;
        var trap = new CastableBuffFields(2616, SkillCastKind.Trap, 6009, 0, trapVars,
            10m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 382, Target: 1);

        var hateVars = new decimal[20]; hateVars[1] = 1600m; hateVars[2] = 15m; hateVars[4] = 20m;
        var provokeAoe = new CastableBuffFields(31124, SkillCastKind.Hate, 0, 0, hateVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 901, Target: 2, ValidRange: 15);

        var reduceVars = new decimal[20]; reduceVars[0] = 50m; reduceVars[2] = 15m;
        var reduceHate = new CastableBuffFields(2637, SkillCastKind.Hate, 0, 0, reduceVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 903, Target: 3, ValidRange: 15);

        var dispelVars = new decimal[20]; dispelVars[1] = 1m; dispelVars[10] = 10m;
        var dispelEnemy = new CastableBuffFields(3607, SkillCastKind.RemoveBadState, 0, 0, dispelVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 402, Target: 1, RequiredTarget: 1, CastRange: 30, IsHarmful: true);

        var cleanseVars = new decimal[20]; cleanseVars[0] = 50m; cleanseVars[1] = 2m;
        var cleanseAlly = new CastableBuffFields(3204, SkillCastKind.RemoveBadState, 13204, 0, cleanseVars,
            15m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 30601, Target: 1, RequiredTarget: 1, CastRange: 30);

        var mpHealVars = new decimal[20]; mpHealVars[3] = 60m; mpHealVars[5] = 10m;
        var mpHeal = new CastableBuffFields(4801, SkillCastKind.Heal, 0, 0, mpHealVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 512, Target: 1, UseOnSelf: true, UseOnCharacter: true);

        var (service, monsters, _, _, _, client, info, m1, m2) = BuildHarness(trap, provokeAoe, reduceHate, dispelEnemy, cleanseAlly, mpHeal);
        var now = ServerClock.Now;

        // Trap placed at (100, 100) with 120u trigger radius detonates on monsters at (150, 100) and (175, 100).
        service.Cast(client, new GameActionPackets.SkillRequest(2616, 1, 1, 100, 100, 0, 0, 1));
        service.ActiveTrapCount.Should().Be(1);
        service.ProcessTraps(now + 10);
        service.ActiveTrapCount.Should().Be(0);
        monsters.GetHp(m1).Should().BeLessThan(5000);
        monsters.GetStates(m1).Should().Contain(s => s.StateId == 6009);

        // AoE provoke adds hate on both monsters; 903 halves it.
        service.Cast(client, new GameActionPackets.SkillRequest(31124, 1, 1, 100, 100, 0, 0, 1));
        var hateAfterProvoke = monsters.GetHate(m2, client);
        hateAfterProvoke.Should().BeGreaterThanOrEqualTo(1600);
        service.Cast(client, new GameActionPackets.SkillRequest(2637, 1, 1, 100, 100, 0, 0, 1));
        monsters.GetHate(m2, client).Should().BeLessThan(hateAfterProvoke);

        // Dispel 402 strips beneficial state 1001 from m1.
        monsters.AddState(m1, 1001, 1, 1, now, now + 1000);
        service.Cast(client, new GameActionPackets.SkillRequest(3607, 1, 1001, 150, 100, 0, 0, 1));
        monsters.GetStates(m1).Should().NotContain(s => s.StateId == 1001);

        // Cleanse 30601 removes harmful state 6006 from player and applies 13204.
        service.ApplyState(client, 6006, 1, 500);
        service.Cast(client, new GameActionPackets.SkillRequest(3204, 1, 1, 100, 100, 0, 0, 1));
        info.ActiveBuffs.Should().NotContain(b => b.StateId == 6006);
        info.ActiveBuffs.Should().Contain(b => b.StateId == 13204);

        // MP heal 512 restores MP.
        info.CharacterMp = 100;
        service.Cast(client, new GameActionPackets.SkillRequest(4801, 1, 1, 100, 100, 0, 0, 1));
        info.CharacterMp.Should().BeGreaterThan(100);
    }

    [Test]
    public void Recall_summon_605_and_summon_resurrection_30501_and_corpse_explosion_1001_work()
    {
        var recallVars = new decimal[20]; recallVars[0] = 164003;
        var recall = new CastableBuffFields(41502, SkillCastKind.RecallSummon, 0, 0, recallVars,
            20m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 605, Target: 1);

        var resVars = new decimal[20]; resVars[0] = 0.5m; resVars[2] = 0.5m;
        var summonRes = new CastableBuffFields(4202, SkillCastKind.Resurrection, 0, 0, resVars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 30501, Target: 1, UseOnCharacter: false, UseOnSummon: true);

        var corpseVars = new decimal[20]; corpseVars[0] = 5m; corpseVars[1] = 4m; corpseVars[6] = 10m;
        var corpse = new CastableBuffFields(3613, SkillCastKind.CorpseExplosion, 13613, 0, corpseVars,
            10m, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: 1001, Target: 3, CastRange: 30, IsHarmful: true);

        var (service, monsters, _, _, creatures, client, info, m1, m2) = BuildHarness(recall, summonRes, corpse);
        var card = new CreatureCard { ItemId = 777, SummonHandle = 888, Level = 50, Hp = 0, Mp = 0, HpKnown = true };
        info.CreatureCards[777] = card;

        service.Cast(client, new GameActionPackets.SkillRequest(41502, 1, 1, 100, 100, 0, 0, 1));
        A.CallTo(() => creatures.FollowWarp(client)).MustHaveHappenedOnceExactly();

        service.Cast(client, new GameActionPackets.SkillRequest(4202, 1, 888, 100, 100, 0, 0, 1));
        A.CallTo(() => creatures.SetSummonVitals(client, card, A<int>.That.IsGreaterThan(0), A<int>._)).MustHaveHappenedOnceExactly();

        service.Cast(client, new GameActionPackets.SkillRequest(3613, 1, 1001, 150, 100, 0, 0, 1));
        monsters.GetHp(m1).Should().BeLessThan(5000);
        monsters.GetHp(m2).Should().BeLessThan(5000);
    }
}
