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
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>
/// The skills whose effect is more than a hit or a state, each with the row of a skill the 7.3 client knows, cast at
/// level 1 by a player of level 150 with 200 attack and 200 magic, 500 of 1000 HP and 400 of 500 MP. Two monsters stand
/// 50 and 75 units away.
/// </summary>
[TestFixture]
public class ExtendedActiveSkillTests
{
    private const uint Player = 1;
    private const uint Near = 1001;
    private const uint Far = 1002;
    private const uint Summon = 888;
    private const int MonsterHp = 100_000;
    private const int Curse = 6007;
    private const int Blessing = 1001;

    private sealed class Dice : ICombatRandom
    {
        public int Roll { get; set; }
        public int Next(int maxExclusive) => Math.Min(Roll, maxExclusive - 1);
    }

    private static CastableSkillRow Row(int id, int effect, decimal[] vars, bool harmful = true, int target = 1, bool aimed = true,
        int state = 0, decimal lasts = 0, decimal levelBase = 0, decimal levelPerSkill = 1, int chance = 100, int perLevel = 0,
        int range = 30, bool corpse = false) =>
        new(id, effect, harmful, target, state, 0, vars.Concat(new decimal[20]).Take(20).ToArray(), lasts, 0m, (int)levelBase,
            levelPerSkill, 0, 0, 0m, 0m, 0m, 0m, 0m, 1, RequiredTarget: aimed ? 1 : 0, CastRange: range, ProbabilityOnHit: chance,
            ProbabilityIncBySlv: perLevel, UseOnCharacter: true, ValidRange: range, IsCorpse: corpse);

    private sealed class Scene : IDisposable
    {
        public SkillCastService Service { get; private init; }
        public MonsterWorldState Monsters { get; private init; }
        public ICombatService Combat { get; private init; }
        public ICreatureService Creatures { get; private init; }
        public GameClient Client { get; private init; }
        public ConnectionInfo Info { get; private init; }
        public long NearId { get; private init; }
        public long FarId { get; private init; }
        public SkillEffectScheduler Effects { get; private init; }
        public StorageTestHarness.FrameConnection Wire { get; private init; }
        public Dice Dice { get; private init; }
        public Dictionary<int, StateRule> Rules { get; private init; }
        public HitIgnore Ignored { get; private set; }

        public static Scene Of(params CastableSkillRow[] rows)
        {
            var repository = A.Fake<ISkillResourceRepository>();
            A.CallTo(() => repository.GetCastableSkills()).Returns(rows);

            var rules = new Dictionary<int, StateRule>
            {
                [Curse] = State(Curse, harmful: true), [6006] = State(6006, harmful: true)
            };
            var states = A.Fake<IStateCatalog>();
            A.CallTo(() => states.Exists(A<int>._)).Returns(true);
            A.CallTo(() => states.GetRule(A<int>._)).ReturnsLazily((int id) => rules.TryGetValue(id, out var rule) ? rule : State(id));

            var stats = A.Fake<IStatService>();
            A.CallTo(() => stats.Compute(A<ConnectionInfo>._)).Returns(new CharacterStatResult(new StatBlock
            {
                MaxHp = 1000, MaxMp = 500, AttackPointRight = 200, MagicPoint = 200, MagicAccuracy = 200, AttackRange = 100
            }, new StatBlock()));

            var monsterRows = A.Fake<IMonsterResourceRepository>();
            A.CallTo(() => monsterRows.GetAll()).Returns(new List<MonsterResourceEntity>
                { new() { Id = 100, Level = 10, Hp = MonsterHp - 200, Mp = 500, Size = 1m, Scale = 1m, Grp = 9 } });
            var monsters = new MonsterWorldState(monsterRows, Options.Create(new MonsterSpawnOptions()));
            var ids = monsters.SpawnDungeonMonsters(new[]
            {
                new MonsterSpawnPoint { MonsterId = 100, Count = 1, X = 150, Y = 100, Layer = 0 },
                new MonsterSpawnPoint { MonsterId = 100, Count = 1, X = 175, Y = 100, Layer = 0 }
            });

            var combat = A.Fake<ICombatService>();
            var creatures = A.Fake<ICreatureService>();
            var effects = new SkillEffectScheduler(false);
            var dice = new Dice();
            var service = new SkillCastService(new BuffCatalog(repository), stats, states, monsters, combat,
                A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), effects: effects, creatures: creatures, runTicks: false,
                random: dice);
            var wire = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
            var client = StorageTestHarness.NewGameClient(wire);
            var info = StorageTestHarness.Session(client);
            var scene = new Scene
            {
                Service = service, Monsters = monsters, Combat = combat, Creatures = creatures, Client = client, Info = info,
                NearId = ids[0], FarId = ids[1], Effects = effects, Wire = wire, Dice = dice, Rules = rules
            };

            HitResult Whole(float damage) => new(Math.Max(1, (int)damage), HitFlags.None);
            A.CallTo(() => combat.RollHit(A<GameClient>._, A<long>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._))
                .ReturnsLazily((GameClient _, long _, float damage, DamageKind _, int _, int _) => Whole(damage));
            A.CallTo(() => combat.RollHit(A<GameClient>._, A<long>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._, A<int>._))
                .ReturnsLazily((GameClient _, long _, float damage, DamageKind _, int _, int _, int _) => Whole(damage));
            A.CallTo(() => combat.RollHit(A<GameClient>._, A<long>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._, A<int>._,
                    A<HitIgnore>._))
                .ReturnsLazily(call =>
                {
                    scene.Ignored = call.GetArgument<HitIgnore>(7);
                    return Whole(call.GetArgument<float>(2));
                });
            A.CallTo(() => combat.ApplyDamage(A<GameClient>._, A<long>._, A<uint>._, A<int>._, A<int>._))
                .ReturnsLazily((GameClient who, long id, uint _, int damage, int _) => monsters.ApplyDamage(id, damage, who));
            A.CallTo(() => combat.GetMonsterStats(A<long>._)).Returns(new StatBlock { MaxHp = MonsterHp, MaxMp = 500 });

            info.CharacterHandle = Player;
            info.CharacterName = "Hero";
            info.CharacterLevel = 150;
            info.CharacterHp = 500;
            info.CharacterMaxHp = 1000;
            info.CharacterMp = 400;
            info.Rebase(100, 100, ServerClock.Now);
            info.SpawnedMonsters[ids[0]] = Near;
            info.SpawnedMonsters[ids[1]] = Far;
            foreach (var row in rows) info.LearnedSkills[row.SkillId] = 1;
            service.Register(client);
            return scene;
        }

        public static StateRule State(int id, bool harmful = false, int group = 0, StateTimeType times = 0, int effect = 0) =>
            new(id, Array.Empty<int>(), 0, times, effect, Array.Empty<decimal>(), harmful, group);

        public SummonPresence CallSummon(int hp = 400, int mp = 300, int maxHp = 2000)
        {
            var stats = new StatBlock { MaxHp = maxHp, MaxMp = 500 };
            var summon = new SummonPresence(Summon, new SummonWorldEntry
                { CardHandle = 777, Code = 2101, Name = "Panther", Enhance = 2, Hp = hp, MaxHp = maxHp, Mp = mp, MaxMp = 500, BaseStats = stats },
                120, 100, 0) { Stats = stats, Hp = hp, Mp = mp };
            Info.Summons = new[] { summon };
            Info.CreatureCards[777] = new CreatureCard { ItemId = 777, SummonHandle = Summon, Level = 50, Hp = hp, Mp = mp, HpKnown = true };
            Info.MainSummonCardId = 777;
            return summon;
        }

        public void Cast(int skill, uint target = Near, float x = 150, float y = 100) =>
            Service.Cast(Client, new GameActionPackets.SkillRequest((ushort)skill, Player, target, x, y, 0, 0, 1));

        public void Wait(uint ticks) => Effects.Tick(unchecked(ServerClock.Now + ticks));

        public int Lost(long monster) => MonsterHp - Monsters.GetHp(monster);
        public int[] StatesOf(long monster) => Monsters.GetStates(monster).Select(s => s.StateId).ToArray();
        public int[] OwnStates => Info.ActiveBuffs.Select(b => b.StateId).ToArray();

        public byte[][] Skills(SkillPacketType type) => Wire.Sent.Where(f =>
            BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 401 && f[31] == (byte)type).ToArray();

        /// <summary>Every hit reported by the fires: its type, its target.</summary>
        public (SkillHitType Type, uint Target, byte[] Bytes)[] Hits() => Skills(SkillPacketType.Fire)
            .Concat(Skills(SkillPacketType.RegionFire)).SelectMany(f => Enumerable.Range(0, BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(55)))
                .Select(i => f.AsSpan(57 + i * 45, 45).ToArray()))
            .Select(h => ((SkillHitType)h[0], BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(1)), h)).ToArray();

        /// <summary>The code the cast was refused with, Success when it was not.</summary>
        public ResultCode Refusal => (ResultCode)Skills(SkillPacketType.Casting)
            .Select(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(52))).LastOrDefault(code => code != 0);

        public void Dispose() => Effects.Dispose();
    }

    private static int I32(byte[] hit, int at) => BinaryPrimitives.ReadInt32LittleEndian(hit.AsSpan(at));

    // ------------------------------------------------------------------------------------- blows that take and break

    [Test]
    public void A_drain_gives_back_a_share_of_its_damage_and_puts_its_state()
    {
        using var scene = Scene.Of(Row(45226, 30002, new[] { 2m, 0.2m, 0m, 0m, 0.12m }, state: 145231, lasts: 10, chance: 30, perLevel: 3));

        scene.Cast(45226);

        scene.Lost(scene.NearId).Should().Be(440, "200 x 2.2");
        scene.Info.CharacterHp.Should().Be(552, "12 % of the damage");
        scene.StatesOf(scene.NearId).Should().Equal(145231);
        scene.Hits().Select(h => (h.Type, h.Target)).Should().Equal((SkillHitType.Damage, Near), (SkillHitType.AddHp, Player),
            (SkillHitType.AddMp, Player), (SkillHitType.Result, Near));
    }

    [Test]
    public void The_state_of_a_blow_is_drawn_under_the_chance_of_the_skill()
    {
        using var scene = Scene.Of(Row(45226, 30002, new[] { 2m, 0.2m, 0m, 0m, 0.12m }, state: 145231, lasts: 10, chance: 30, perLevel: 3));
        scene.Dice.Roll = 60;

        scene.Cast(45226);

        scene.Lost(scene.NearId).Should().Be(440);
        scene.StatesOf(scene.NearId).Should().BeEmpty("33 chances in 100, and 60 was drawn");
    }

    [Test]
    public void A_mana_burn_goes_through_the_defence_and_takes_the_mana_away()
    {
        using var scene = Scene.Of(Row(3030, 237, new[] { 250m, 150m, 36m, 250m, 90m, 20m }));

        scene.Cast(3030);

        scene.Ignored.Should().Be(HitIgnore.Defence);
        scene.Lost(scene.NearId).Should().Be(340, "250 + 90");
        scene.Monsters.GetMp(scene.NearId).Should().Be(300, "500 + 20 x level 10 - (250 + 150)");
        scene.Info.CharacterMp.Should().Be(400, "nobody gains it");
        I32(scene.Hits().Single(h => h.Type == SkillHitType.AddMp).Bytes, 9).Should().Be(-400);
    }

    [Test]
    public void A_blow_that_feeds_on_a_state_needs_it_and_removes_it()
    {
        using var scene = Scene.Of(Row(45323, 240, new[] { 145222m, 0m, 0m, 0m, 1m, 4m, 0.3m }));

        scene.Cast(45323);
        scene.Refusal.Should().Be(ResultCode.NotActable);
        scene.Lost(scene.NearId).Should().Be(0);

        scene.Monsters.AddState(scene.NearId, 145222, 1, 1, ServerClock.Now, ServerClock.Now + 1000);
        scene.Cast(45323);
        scene.Lost(scene.NearId).Should().Be(860, "200 x 4.3");
        scene.StatesOf(scene.NearId).Should().BeEmpty();
    }

    [Test]
    public void One_state_among_those_of_the_skill_is_drawn()
    {
        using var scene = Scene.Of(Row(31202, 239, new[] { 3m, 0m, 0.09m, 3000m, 0m, 90m, 6019m, 6007m, 314096m }, state: 6006,
            lasts: 8, levelBase: 20, levelPerSkill: 0));
        scene.Dice.Roll = 2;

        scene.Cast(31202);

        scene.Lost(scene.NearId).Should().Be(3600, "200 x 3 + 3000");
        scene.StatesOf(scene.NearId).Should().Equal(6007);
        scene.Monsters.GetStates(scene.NearId).Single().StateLevel.Should().Be(20);
    }

    [Test]
    public void A_shield_blow_stuns_only_the_one_whose_cast_it_breaks()
    {
        using var scene = Scene.Of(Row(3814, 117, new[] { 210m, 70m, 80m, 0m, 0m, 2m, 0m, 2m }, state: 6013, lasts: 2, chance: 50));

        scene.Cast(3814);
        scene.StatesOf(scene.NearId).Should().BeEmpty("it was casting nothing");

        scene.Monsters.BeginCast(scene.NearId, magical: true);
        scene.Cast(3814);
        scene.StatesOf(scene.NearId).Should().Equal(6013);
        scene.Monsters.EndCast(scene.NearId).Should().BeTrue("its spell was broken");
    }

    [TestCase(41506, 307, new[] { 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 7 }, TestName = "A state for some creatures refuses the others")]
    [TestCase(47026, 234, new[] { 3, 0, 0, 0, 0, 0, 5, 1, 8, 0, 10 }, TestName = "A death blow for the undead refuses the others")]
    public void A_skill_for_some_creatures_refuses_the_others(int id, int effect, int[] vars)
    {
        using var scene = Scene.Of(Row(id, effect, vars.Select(v => (decimal)v).ToArray(), state: effect == 307 ? 6008 : 0, lasts: 4));

        scene.Cast(id);

        scene.Refusal.Should().Be(ResultCode.LimitRace, "the monster is of group 9");
        scene.Lost(scene.NearId).Should().Be(0);
        scene.StatesOf(scene.NearId).Should().BeEmpty();
    }

    // -------------------------------------------------------------------------------------------- pushes and rushes

    [Test]
    public void A_blow_pushes_its_target_away_and_holds_it()
    {
        using var scene = Scene.Of(Row(2313, 30006, new[] { 1.1m, 0.05m, 0m, 44m, 0.05m, 35m, 0m, 0m, 1m, 0.3m, 0m, 0.2m }, state: 6006,
            lasts: 2));

        scene.Cast(2313);

        scene.Monsters.GetPosition(scene.NearId).X.Should().BeApproximately(165.6f, 0.01f, "1.3 m further");
        var hit = scene.Hits().First();
        hit.Type.Should().Be(SkillHitType.DamageWithKnockBack);
        BinaryPrimitives.ReadSingleLittleEndian(hit.Bytes.AsSpan(32)).Should().BeApproximately(165.6f, 0.01f);
        BinaryPrimitives.ReadUInt32LittleEndian(hit.Bytes.AsSpan(41)).Should().Be(20u, "0.2 s");
        scene.StatesOf(scene.NearId).Should().Equal(6006);
    }

    [Test]
    public void A_rush_runs_to_its_target_first_and_strikes_there()
    {
        using var scene = Scene.Of(Row(2019, 151, new[] { 0m, 80m, 200m, 2m, 35m, 0m, 0m, 0m, 1m, 0.2m, 0.2m, 5m }, state: 6006, lasts: 1,
            chance: 85));

        scene.Cast(2019);
        scene.Lost(scene.NearId).Should().Be(0, "it is still running");
        var rush = scene.Hits().Single();
        rush.Type.Should().Be(SkillHitType.Rush);
        rush.Bytes[5].Should().Be(1);
        BinaryPrimitives.ReadSingleLittleEndian(rush.Bytes.AsSpan(6)).Should().BeApproximately(138f, 0.01f, "the two bodies touch");
        scene.Info.IsHeld(ServerClock.Now).Should().BeTrue("a rushing player does not walk elsewhere");

        scene.Wait(40);
        scene.Lost(scene.NearId).Should().Be(880, "200 + 80 + 3 m x 200");
        scene.Info.PositionAt(ServerClock.Now).X.Should().BeApproximately(138f, 0.01f);
        scene.StatesOf(scene.NearId).Should().Equal(6006);
        scene.Skills(SkillPacketType.Complete).Should().ContainSingle();
    }

    [Test]
    public void A_rush_needs_room()
    {
        using var scene = Scene.Of(Row(2019, 151, new[] { 0m, 80m, 200m, 2m, 35m, 0m, 0m, 0m, 1m, 0.2m, 0.2m, 5m }));
        scene.Info.Rebase(130, 100, ServerClock.Now);

        scene.Cast(2019);

        scene.Refusal.Should().Be(ResultCode.NotActable, "20 units away, and 24 are needed");
    }

    // --------------------------------------------------------------------------------------------------- the chains

    [Test]
    public void A_chain_weakens_at_each_hop_and_stops_when_nobody_is_left()
    {
        using var scene = Scene.Of(Row(31312, 32062, new[] { 5.7m, 0m, 0.171m, 600m, 5m, 0m, -0.2m, 0m, 0m, 10m, 0m, 0m, 3m }, range: 18));

        scene.Cast(31312);
        scene.Lost(scene.NearId).Should().Be(1140, "200 x 5.7");
        scene.Lost(scene.FarId).Should().Be(0, "the second hop comes a quarter of a second later");

        for (uint hop = 1; hop <= 5; hop++) scene.Wait(hop * 26);
        scene.Lost(scene.NearId).Should().Be(1140);
        scene.Lost(scene.FarId).Should().Be(912, "a fifth weaker");
        var fires = scene.Skills(SkillPacketType.Fire);
        fires.Select(f => BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(57 + 32))).Should().Equal(new[] { Player, Near },
            "each hop leaves from the one before");
        fires.Should().OnlyContain(f => f[48] == 1);
    }

    [Test]
    public void A_chain_that_comes_back_hits_the_same_ones_again()
    {
        using var scene = Scene.Of(Row(31411, 32062, new[] { 3.7m, 0m, 0.111m, 600m, 10m, 0m, 0.2m, 0m, 0m, 10m, 1m, 0m, 3m }, range: 18));

        scene.Cast(31411);
        for (uint hop = 1; hop <= 11; hop++) scene.Wait(hop * 26);

        scene.Hits().Select(h => h.Target).Should().Equal(Near, Far, Near, Far, Near, Far, Near, Far, Near, Far);
        scene.Lost(scene.NearId).Should().BeCloseTo(740 + 1036 + 1332 + 1628 + 1924, 5, "a fifth stronger at each hop");
    }

    [Test]
    public void A_healing_chain_goes_from_the_player_to_the_summon()
    {
        using var scene = Scene.Of(Row(21504, 32063, new[] { 1m, 0.04m, 0.006m, 0m, 4m, 0m, -0.2m, 0m, 0m, 10m, 1m, 2m, 2m }, harmful: false));
        scene.Info.CharacterHp = 200;
        var summon = scene.CallSummon(hp: 200, maxHp: 5000);

        scene.Cast(21504, Player, 100);
        scene.Info.CharacterHp.Should().Be(408, "200 x 1.04");
        summon.Hp.Should().Be(200);

        for (uint hop = 1; hop <= 4; hop++) scene.Wait(hop * 26);
        scene.Hits().Select(h => (h.Type, h.Target)).Should().Equal((SkillHitType.ChainHeal, Player), (SkillHitType.ChainHeal, Summon),
            (SkillHitType.ChainHeal, Player), (SkillHitType.ChainHeal, Summon));
        scene.Skills(SkillPacketType.Complete).Should().ContainSingle();
    }

    // ----------------------------------------------------------------------------------------------------- the traps

    [Test]
    public void A_trap_waits_for_somebody_to_walk_on_it()
    {
        using var scene = Scene.Of(Row(2616, 382, new[] { 2.5m, 300m, 25m, 60m, 0m, 3m }, harmful: false, aimed: false, state: 6009, lasts: 10,
            chance: 85));

        scene.Cast(2616, 0, 100);
        scene.Service.ProcessTraps(ServerClock.Now);
        scene.Service.ActiveTrapCount.Should().Be(1, "the nearest monster is 50 units away, and it springs within 30");

        scene.Info.Rebase(140, 100, ServerClock.Now);
        scene.Cast(2616, 0, 140);
        scene.Service.ActiveTrapCount.Should().Be(1, "a new trap replaces the one before");
        scene.Service.ProcessTraps(ServerClock.Now);

        scene.Service.ActiveTrapCount.Should().Be(0);
        scene.Lost(scene.NearId).Should().Be(325, "300 + 25");
        scene.Lost(scene.FarId).Should().Be(325, "35 units away, and it reaches 36");
        scene.StatesOf(scene.NearId).Should().Equal(6009);
    }

    [Test]
    public void A_trap_left_alone_goes_away()
    {
        using var scene = Scene.Of(Row(2616, 382, new[] { 2.5m, 300m, 25m, 60m, 0m, 3m }, harmful: false, aimed: false));

        scene.Cast(2616, 0, 100);
        scene.Service.ProcessTraps(unchecked(ServerClock.Now + 6100));

        scene.Service.ActiveTrapCount.Should().Be(0);
        scene.Lost(scene.NearId).Should().Be(0);
    }

    [Test]
    public void A_lasting_trap_strikes_again_and_again()
    {
        using var scene = Scene.Of(Row(2617, 384, new[] { 5m, 0m, 145m, 60m, 0m, 5m, 1m, 10m, 0m, 2m }, harmful: false, aimed: false));

        scene.Cast(2617, 0, 100);
        scene.Service.ProcessTraps(ServerClock.Now);
        for (uint blow = 1; blow <= 7; blow++) scene.Wait(blow * 201);

        scene.Lost(scene.NearId).Should().Be(145 * 6, "every 2 s for 10 s");
    }

    // ----------------------------------------------------------------------------------------------- hate and states

    [Test]
    public void Hate_is_drawn_around_the_caster_and_forgotten()
    {
        using var scene = Scene.Of(
            Row(31124, 901, new[] { 0m, 1600m, 6m, 0m, 20m, 20m, 4m }, harmful: false, target: 2, aimed: false),
            Row(2637, 903, new[] { 100m, 0m, 12m, 0m, 5m, 60m, 5m }, harmful: false, target: 3, aimed: false));

        scene.Dice.Roll = 24;
        scene.Cast(31124, 0, 100);
        scene.Monsters.GetHate(scene.NearId, scene.Client).Should().Be(0, "24 chances in 100, and 24 was drawn");

        scene.Dice.Roll = 23;
        scene.Cast(31124, 0, 100);
        scene.Monsters.GetHate(scene.NearId, scene.Client).Should().Be(1600);
        scene.Monsters.GetHate(scene.FarId, scene.Client).Should().Be(0, "75 units away, and it reaches 72");

        scene.Cast(2637, 0, 100);
        scene.Monsters.GetHate(scene.NearId, scene.Client).Should().Be(0);
    }

    [Test]
    public void A_dispel_takes_the_good_states_up_to_its_level()
    {
        using var scene = Scene.Of(Row(3607, 402, new[] { 0m, 1m, 1m, 0m, 0m, 0m, 0m, 0m, 1m, 0m, 5m, 1m }, range: 16));
        var now = ServerClock.Now;
        scene.Monsters.AddState(scene.NearId, Blessing, 1, 1, now, now + 1000);
        scene.Monsters.AddState(scene.NearId, 1002, 1, 2, now, now + 1000);
        scene.Monsters.AddState(scene.NearId, Curse, 1, 1, now, now + 1000);

        scene.Dice.Roll = 5;
        scene.Cast(3607);
        scene.StatesOf(scene.NearId).Should().HaveCount(3, "5 chances in 100, and 5 was drawn");

        scene.Dice.Roll = 4;
        scene.Cast(3607);
        scene.StatesOf(scene.NearId).Should().BeEquivalentTo(new[] { 1002, Curse }, "one is above its level, the other harmful");
    }

    [Test]
    public void A_cleansing_takes_one_state_of_its_group_and_leaves_its_own()
    {
        using var scene = Scene.Of(Row(3204, 30601, new[] { 50m, 2m, 0m, 1m, 0m, 403m }, harmful: false, state: 13204, lasts: 1));
        scene.Rules[6002] = Scene.State(6002, true, 403, StateTimeType.EraseOnDead);
        scene.Rules[6003] = Scene.State(6003, true, 404, StateTimeType.EraseOnDead);
        scene.Service.ApplyState(scene.Client, 6002, 1, 500);
        scene.Service.ApplyState(scene.Client, 6003, 1, 500);

        scene.Cast(3204, Player, 100);

        scene.OwnStates.Should().BeEquivalentTo(new[] { 6003, 13204 });
    }

    [Test]
    public void States_for_the_target_and_states_for_the_caster()
    {
        using var scene = Scene.Of(Row(21308, 311, new[] { 311007m, 0m, 0m, 0m, 0m, 311006m }, lasts: 10));

        scene.Cast(21308);

        scene.StatesOf(scene.NearId).Should().Equal(311007);
        scene.OwnStates.Should().Equal(311006);
    }

    [Test]
    public void States_of_a_region_reach_whoever_stands_around_the_target()
    {
        using var scene = Scene.Of(Row(9535, 302, new[] { 0m, 0m, 0m, 0m, 0m, 3m, 3m }, target: 2, state: 6008, lasts: 5));

        scene.Cast(9535);

        scene.StatesOf(scene.NearId).Should().Equal(6008);
        scene.StatesOf(scene.FarId).Should().Equal(6008);
    }

    [Test]
    public void A_friendly_region_puts_all_its_states_and_a_random_one_puts_one()
    {
        using var scene = Scene.Of(
            Row(3412, 302, new[] { 2508m, 0m, 0m, 0m, 0m, 4m, 1m }, harmful: false, target: 2, state: 2506, lasts: 1800),
            Row(21420, 313, new[] { 314078m, 314079m, 314080m, 314081m, 314082m, 15m, 2m }, harmful: false, target: 51, aimed: false,
                state: 314077, lasts: 1800));

        scene.Cast(3412, Player, 100);
        scene.OwnStates.Should().BeEquivalentTo(new[] { 2506, 2508 });

        scene.Dice.Roll = 3;
        scene.Cast(21420, Player, 100);
        scene.OwnStates.Should().BeEquivalentTo(new[] { 2506, 2508, 314080 });
    }

    [Test]
    public void The_steps_of_a_curse_are_climbed_one_cast_after_the_other()
    {
        using var scene = Scene.Of(Row(47011, 310, new[] { 147011m, 100m, 0m, 147021m, 100m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 4m, 0.3m, 0m, 15m }));

        scene.Cast(47011);
        scene.StatesOf(scene.NearId).Should().Equal(147011);
        scene.Cast(47011);
        scene.StatesOf(scene.NearId).Should().Equal(147021);
        scene.Lost(scene.NearId).Should().Be(0);
        scene.Cast(47011);
        scene.StatesOf(scene.NearId).Should().BeEmpty();
        scene.Lost(scene.NearId).Should().Be(860, "the last step sets off 200 x 4.3");
    }

    [Test]
    public void A_cast_breaker_needs_a_cast_of_its_family()
    {
        using var scene = Scene.Of(Row(3806, 304, new[] { 2m, 0m, 8m, 2m, 6013m, 0m, 1m, 0m, 1.5m, 0m, 0.2m, 100m }));

        scene.Monsters.BeginCast(scene.NearId, magical: false);
        scene.Cast(3806);
        scene.StatesOf(scene.NearId).Should().BeEmpty("it only breaks the magical ones");
        scene.Monsters.EndCast(scene.NearId).Should().BeFalse();

        scene.Monsters.BeginCast(scene.NearId, magical: true);
        scene.Cast(3806);
        scene.StatesOf(scene.NearId).Should().Equal(6013);
        scene.Monsters.EndCast(scene.NearId).Should().BeTrue();
    }

    // ------------------------------------------------------------------------------------- the corpse and the summon

    [Test]
    public void A_corpse_explodes_once_and_a_living_monster_does_not()
    {
        using var scene = Scene.Of(Row(3613, 1001, new[] { 5m, 4m, 3m, 1m, 3m, 0m, 6m }, target: 3, state: 13613, lasts: 10, range: 16, corpse: true));
        scene.Cast(3613);
        scene.Lost(scene.FarId).Should().Be(0, "it is alive");

        scene.Monsters.TryKill(scene.NearId, DateTime.UtcNow.AddMinutes(1));
        A.CallTo(() => scene.Combat.RemoveCorpse(scene.NearId)).Returns(true).Once();
        scene.Cast(3613);
        scene.Lost(scene.FarId).Should().Be(9, "5 + 4, 25 units from the corpse");
        scene.StatesOf(scene.FarId).Should().Equal(13613);

        scene.Cast(3613);
        scene.Lost(scene.FarId).Should().Be(9, "the corpse is gone");
    }

    [Test]
    public void A_blast_springs_from_a_corpse_and_takes_it()
    {
        using var scene = Scene.Of(Row(3803, 265, new[] { 0m, 0m, 0m, 0m, 450m, 70m, 0m, 0m, 0m, 5m, 0m, 7m }, target: 3, range: 16, corpse: true));
        scene.Cast(3803);
        (scene.Lost(scene.NearId), scene.Lost(scene.FarId)).Should().Be((0, 0), "it is alive");

        scene.Monsters.TryKill(scene.NearId, DateTime.UtcNow.AddMinutes(1));
        A.CallTo(() => scene.Combat.RemoveCorpse(scene.NearId)).Returns(true).Once();
        scene.Cast(3803);
        scene.Lost(scene.FarId).Should().Be(450, "the damage of the spell, 25 units from the corpse");

        scene.Cast(3803);
        scene.Lost(scene.FarId).Should().Be(450, "the corpse is gone");
    }

    [Test]
    public void A_corpse_feeds_its_eater()
    {
        using var scene = Scene.Of(Row(3212, 511, new[] { 0m, 0m, 0m, 40m, 0m, 35m }, range: 16, corpse: true));
        scene.Monsters.TryKill(scene.NearId, DateTime.UtcNow.AddMinutes(1));
        A.CallTo(() => scene.Combat.RemoveCorpse(scene.NearId)).Returns(true);

        scene.Cast(3212);

        scene.Info.CharacterMp.Should().Be(440);
        scene.Info.CharacterHp.Should().Be(500);
    }

    [Test]
    public void The_summon_gives_its_mana_to_its_master()
    {
        using var scene = Scene.Of(Row(4801, 512, new[] { 0m, 0m, 0m, 40m, 0m, 10m, 1m }, harmful: false, aimed: false, range: 20));
        scene.CallSummon();

        scene.Cast(4801, Player, 100);

        scene.Info.CharacterMp.Should().Be(440);
        var summon = scene.Info.Summons.Should().ContainSingle().Subject;
        (summon.Hp, summon.Mp).Should().Be((400, 260));
        A.CallTo(() => scene.Creatures.ShowSummonVitals(scene.Client, A<CreatureCard>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void A_transformation_needs_the_summon_and_may_keep_it()
    {
        using var scene = Scene.Of(
            Row(41502, 605, new[] { 164003m, 6522m, 0m, 0m, 0m, 0m, 1m }, harmful: false, aimed: false, lasts: 1200, levelBase: 20, levelPerSkill: 0),
            Row(64001, 605, new[] { 164001m, 6513m }, harmful: false, aimed: false, lasts: 100, levelBase: 1, levelPerSkill: 0));
        scene.Rules[164003] = new StateRule(164003, Array.Empty<int>(), 0, 0, 114, new[] { 0m, 0m, 1m, 1m });
        scene.Cast(41502, Player, 100);
        scene.Refusal.Should().Be(ResultCode.NotActable, "no creature is out");

        scene.CallSummon();
        scene.Cast(41502, Player, 100);
        scene.OwnStates.Should().BeEquivalentTo(new[] { 164003, 6522 });
        var form = scene.Info.ActiveBuffs.Single(b => b.StateId == 164003);
        form.Value.Should().Be(2101, "the client draws the master as this creature");
        form.Text.Should().Be("Panther|2");
        A.CallTo(() => scene.Creatures.Unsummon(A<GameClient>._, A<uint>._)).MustNotHaveHappened();

        scene.Cast(64001, Player, 100);
        A.CallTo(() => scene.Creatures.Unsummon(scene.Client, 777)).MustHaveHappenedOnceExactly();
        scene.OwnStates.Should().Contain(new[] { 164001, 6513 });
    }

    [Test]
    public void Healing_ground_heals_at_each_beat()
    {
        using var scene = Scene.Of(Row(3901, 353, new[] { 190m, 15m, 0m, 0m, 0m, 0m, 2m, 10m, 0m, 15m, 2m }, harmful: false, target: 4,
            aimed: false, range: 1));

        scene.Cast(3901, 0, 100);
        var first = scene.Info.CharacterHp;
        scene.Wait(201);
        scene.Info.CharacterHp.Should().BeGreaterThan(first).And.BeLessThanOrEqualTo(1000);
    }
}
