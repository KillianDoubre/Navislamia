using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
public class CreatureExtendedSkillTests
{
    private const uint MonsterHandle = 0x40000001;

    private static (SkillCastService Service, MonsterWorldState Monsters, IItemCostLedger Costs, GameClient Master, ConnectionInfo Info, SummonPresence Actor, long MonsterId) Build(
        params CastableBuffFields[] skills)
    {
        var catalog = A.Fake<IBuffCatalog>();
        foreach (var s in skills)
        {
            var local = s;
            CastableBuffFields ignored;
            A.CallTo(() => catalog.TryGet(local.SkillId, out ignored))
                .Returns(true)
                .AssignsOutAndRefParameters(local);
        }

        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.Exists(A<int>._)).Returns(true);
        A.CallTo(() => states.GetRule(A<int>._))
            .ReturnsLazily((int id) => new StateRule(id, Array.Empty<int>(), 0, (StateTimeType)0, 0, Array.Empty<decimal>(),
                IsHarmful: id is 6006 or 147011 or 147021 or 147019));

        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500, AttackRange = 50, MagicPoint = 150 }, new StatBlock()));

        var monsterRepo = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => monsterRepo.GetAll())
            .Returns(new List<MonsterResourceEntity> { new() { Id = 2101, Level = 5, Hp = 10000, Mp = 500, Size = 1, Scale = 1 } });
        var monsters = new MonsterWorldState(monsterRepo, Options.Create(new MonsterSpawnOptions()));
        var monsterId = monsters.SpawnDungeonMonsters(new[] { new MonsterSpawnPoint { MonsterId = 2101, Count = 1, X = 110, Y = 100, Layer = 0 } })[0];

        var combat = A.Fake<ICombatService>();
        A.CallTo(() => combat.GetMonsterStats(A<long>._)).Returns(new StatBlock { MaxHp = 10000, MaxMp = 500 });
        A.CallTo(() => combat.ApplyDamage(A<GameClient>._, A<long>._, A<uint>._, A<int>._, A<int>._))
            .ReturnsLazily((GameClient c, long id, uint _, int dmg, int hate) =>
            {
                if (hate > 0) monsters.AddHate(id, c, hate);
                return monsters.ApplyDamage(id, dmg, c);
            });

        var players = A.Fake<IPlayerVisibilityService>();
        var registry = new PlayerRegistry();
        A.CallTo(() => players.Registry).Returns(registry);
        A.CallTo(() => players.Observers(A<GameClient>._)).Returns(Array.Empty<GameClient>());

        var creatureCatalog = new CreatureCatalog(Options.Create(new CreatureCatalogOptions
        {
            Summons = { new SummonResourceOptions { Id = 2101, Form = 1, CardId = 540014, StatId = 2101, RunSpeed = 100, AttackRange = 1f, Size = 2.4f, Scale = 1, Stats = new float[] { 14, 7, 16, 5, 10, 8, 10 } } }
        }));
        var creatures = new CreatureService(creatureCatalog, A.Fake<ICharacterService>(), monsters, combat,
            new SummonWorldService(players), players, runTicks: false);

        var costs = A.Fake<IItemCostLedger>();
        A.CallTo(() => costs.GrantAsync(A<GameClient>._, A<int>._, A<long>._)).Returns(Task.FromResult(true));

        var service = new SkillCastService(catalog, stats, states, monsters, combat, A.Fake<IFieldPropCatalog>(),
            A.Fake<IWarpService>(), players, new SkillEffectScheduler(false), runTicks: false, creatures: creatures, costs: costs,
            random: A.Fake<ICombatRandom>());

        var master = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()),
            playerVisibilityService: players, combatService: combat, creatureService: creatures, skillCastService: service);
        var info = StorageTestHarness.Session(master);
        info.CharacterHandle = 7;
        info.CharacterName = "Tamer";
        info.CharacterHp = 500;
        info.CharacterMaxHp = 1000;
        info.CharacterMp = 300;
        info.CharacterLevel = 150;
        info.Rebase(100, 100, ServerClock.Now);
        info.SummonSlots = new long[6];
        info.SpawnedMonsters[monsterId] = MonsterHandle;
        registry.Register(7, master);
        service.Register(master);

        var card = new CreatureCard
        {
            ItemId = 60, Code = 540014, Amount = 1, Flag = CreatureRules.WithSummonFlag(ItemFlag.None),
            SummonId = 60, SummonCode = 2101, Level = 50, Hp = 500, Mp = 300, HpKnown = true
        };
        foreach (var s in skills) card.Skills[s.SkillId] = 5;
        info.CreatureCards[60] = card;
        info.SummonSlots[0] = 60;

        creatures.Summon(master, 60).Should().BeTrue();
        var actor = info.Summons[0];
        actor.Stats = new StatBlock
        {
            MaxHp = 1000, MaxMp = 500, AttackPointRight = 150, MagicPoint = 150,
            MagicAccuracy = 500, AccuracyRight = 500, AttackRange = 50, CastingSpeed = 100
        };
        actor.Hp = 500;
        actor.Mp = 300;
        actor.PositionProvider = _ => (100, 100);

        return (service, monsters, costs, master, info, actor, monsterId);
    }

    [Test]
    public void Creature_create_item_9001_grants_item_to_master()
    {
        var vars = new decimal[20];
        vars[0] = 691204; // Orc Tooth
        vars[2] = 1;
        var createItem = new CastableBuffFields(45804, SkillCastKind.CreateItem, 0, 0, vars,
            0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 1, EffectType: 9001, Target: 1);

        var (service, _, costs, master, _, actor, _) = Build(createItem);
        service.Cast(master, new GameActionPackets.SkillRequest(45804, actor.Handle, actor.Handle, 100, 100, 0, 0, 1));

        A.CallTo(() => costs.GrantAsync(master, 691204, 1L)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void A_creature_makes_a_monster_forget_its_master()
    {
        var vars = new decimal[] { 50, 5, 10, 2, 5, 60, 4, 0, 0, 0, 147019, 0, 1, 0, 100, 10, 0, 0, 0, 0 };
        var forget = new CastableBuffFields(47015, SkillCastKind.Hate, 0, 0, vars,
            0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 1, EffectType: 904, Target: 1, RequiredTarget: 1, CastRange: 16);
        var (service, monsters, _, master, info, actor, monsterId) = Build(forget);
        monsters.AddHate(monsterId, master, 1000);

        service.Cast(master, new GameActionPackets.SkillRequest(47015, actor.Handle, info.CharacterHandle, 100, 100, 0, 0, 1));

        monsters.GetHate(monsterId, master).Should().BeInRange(449, 451, "55 % of it is forgotten");
        info.ActiveBuffs.Should().Contain(b => b.StateId == 147019);
    }

    [Test]
    public void A_creature_climbs_the_steps_of_its_curse()
    {
        var vars = new decimal[] { 147011, 100, 0, 147021, 100, 0, 0, 0, 0, 0, 0, 0, 4, 0.3m, 0, 15, 0, 0, 0, 0 };
        var curse = new CastableBuffFields(47011, SkillCastKind.Debuff, 0, 0, vars,
            0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 1, EffectType: 310, Target: 1, RequiredTarget: 1, CastRange: 16, IsHarmful: true, ProbabilityOnHit: 100);
        var (service, monsters, _, master, _, actor, monsterId) = Build(curse);
        void Cast() => service.Cast(master, new GameActionPackets.SkillRequest(47011, actor.Handle, MonsterHandle, 110, 100, 0, 0, 1));

        Cast();
        monsters.GetStates(monsterId).Select(s => s.StateId).Should().Equal(147011);
        Cast();
        monsters.GetStates(monsterId).Select(s => s.StateId).Should().Equal(147021);
    }

    [Test]
    public void A_creature_heals_everybody_around_by_a_share_of_their_own_life()
    {
        var vars = new decimal[20];
        vars[5] = 0.25m;
        vars[10] = 30m;
        vars[11] = 2m;
        var areaHeal = new CastableBuffFields(46031, SkillCastKind.Heal, 0, 0, vars,
            0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 1, EffectType: 522, Target: 2, ValidRange: 30, UseOnSelf: true, UseOnParty: true, UseOnCharacter: true, UseOnSummon: true);
        var (service, _, _, master, info, actor, _) = Build(areaHeal);
        info.CharacterHp = 400;
        info.CharacterMp = 100;

        service.Cast(master, new GameActionPackets.SkillRequest(46031, actor.Handle, actor.Handle, 100, 100, 0, 0, 1));

        (info.CharacterHp, info.CharacterMp).Should().Be((400, 225), "522 gives MP: a quarter of 500");
    }
}
