using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.MonsterSkills;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>
/// What a monster's skills do beyond their damage, and when. The monster has 100 attack and magic and stands at
/// (100, 100); its target, 1000 HP, stands at (200, 100).
/// </summary>
[TestFixture]
public class MonsterSkillEffectTests
{
    private const int Link = 77;
    private const int Caster = 2101;
    private const int Minion = 2102;
    private const uint Target = 1234;
    private const uint Now = 10_000;

    private sealed class Dice : ICombatRandom
    {
        public int Roll { get; set; }
        public int Next(int maxExclusive) => Math.Min(Roll, maxExclusive - 1);
    }

    private static CastableSkillRow Row(int effect, bool harmful = true, int state = 0, decimal lasts = 10, decimal cast = 0,
        int chance = 100, bool aimed = true, params (int Index, decimal Value)[] vars)
    {
        var values = new decimal[20];
        foreach (var (index, value) in vars) values[index] = value;
        return new CastableSkillRow(9001, effect, harmful, 1, state, 0, values, lasts, 0m, 1, 0m, 0, 0, cast, 0m, 0m, 0m, 0m, 0,
            RequiredTarget: aimed ? 1 : 0, CastRange: 30, ProbabilityOnHit: chance);
    }

    private sealed class Scene : IDisposable
    {
        private readonly PlayerRegistry _registry = new();
        private readonly Dictionary<GameClient, StorageTestHarness.FrameConnection> _wires = new();

        public MonsterWorldState World { get; }
        public ICombatService Combat { get; } = A.Fake<ICombatService>();
        public ISkillCastService Casts { get; } = A.Fake<ISkillCastService>();
        public SkillEffectScheduler Effects { get; } = new(false);
        public Dice Dice { get; } = new();
        public MonsterSkillService Service { get; }
        public GameClient Player { get; }
        public long Id { get; }
        public HitIgnore Ignored { get; private set; }
        public HitFlags Flags { get; set; }

        public Scene(CastableSkillRow row)
        {
            var skills = A.Fake<ISkillResourceRepository>();
            A.CallTo(() => skills.GetSkillRows(A<IReadOnlyCollection<int>>._)).Returns(new[] { row });
            var catalog = new MonsterSkillCatalog(Options.Create(new MonsterSkillOptions
            {
                Links = { [Link] = new List<MonsterSkillEntryOptions> { new() { SkillId = row.SkillId, Level = 1, Probability = 1 } } }
            }), skills);

            var monsters = A.Fake<IMonsterResourceRepository>();
            A.CallTo(() => monsters.GetAll()).Returns(new[] { Caster, Minion }
                .Select(id => new MonsterResourceEntity
                    { Id = id, Level = 1, Hp = 980, Size = 1, Scale = 1, RunSpeed = 100, MonsterSkillLinkId = id == Caster ? Link : 0 })
                .ToArray());
            World = new MonsterWorldState(monsters, Options.Create(new MonsterSpawnOptions()));
            Id = World.SpawnDungeonMonsters(new[] { new MonsterSpawnPoint { MonsterId = Caster, Count = 1, X = 100, Y = 100 } })[0];

            A.CallTo(() => Combat.GetMonsterStats(A<long>._))
                .Returns(new StatBlock { AttackPointRight = 100, MagicPoint = 100, MagicAccuracy = 100 });
            A.CallTo(() => Combat.GetPlayerStats(A<GameClient>._)).Returns(new StatBlock { MaxHp = 1000, MaxMp = 500 });
            HitResult Whole(float damage) => new((Flags & HitFlags.Miss) != 0 ? 0 : (int)damage, Flags);
            A.CallTo(() => Combat.RollMonsterHit(A<long>._, A<GameClient>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._))
                .ReturnsLazily((long _, GameClient _, float damage, DamageKind _, int _, int _) => Whole(damage));
            A.CallTo(() => Combat.RollMonsterHit(A<long>._, A<GameClient>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._, A<int>._))
                .ReturnsLazily((long _, GameClient _, float damage, DamageKind _, int _, int _, int _) => Whole(damage));
            A.CallTo(() => Combat.RollMonsterHit(A<long>._, A<GameClient>._, A<float>._, A<DamageKind>._, A<int>._, A<int>._, A<int>._,
                A<HitIgnore>._)).ReturnsLazily(call =>
            {
                Ignored = call.GetArgument<HitIgnore>(7);
                return Whole(call.GetArgument<float>(2));
            });
            A.CallTo(() => Combat.DamagePlayer(A<GameClient>._, A<int>._, A<long>._, A<bool>._))
                .ReturnsLazily((GameClient who, int damage, long _, bool _) =>
                    Info(who).CharacterHp = Math.Max(0, Info(who).CharacterHp - damage));

            var players = A.Fake<IPlayerVisibilityService>();
            A.CallTo(() => players.Registry).Returns(_registry);
            Service = new MonsterSkillService(catalog, World, Combat, Casts, Dice, players, effects: Effects);
            Player = Enter(Target, 200);
        }

        public static ConnectionInfo Info(GameClient client) => StorageTestHarness.Session(client);

        public GameClient Enter(uint handle, float x, int hp = 1000, byte layer = 0)
        {
            var wire = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
            var client = StorageTestHarness.NewGameClient(wire);
            var info = Info(client);
            info.CharacterHandle = handle;
            info.CharacterLevel = 1;
            info.CharacterHp = hp;
            info.CharacterMp = 400;
            info.Layer = layer;
            info.Rebase(x, 100, Now);
            info.SpawnedMonsters[Id] = 0x40000000 + handle;
            foreach (var peer in _registry.Clients.ToArray())
            {
                info.SpawnedPlayers[Info(peer).CharacterHandle] = default;
                Info(peer).SpawnedPlayers[handle] = default;
            }

            _registry.Register(handle, client);
            _wires[client] = wire;
            return client;
        }

        public uint Cast()
        {
            Service.TryCast(Player, Id, 0x40000000 + Target, Now, out var ticks).Should().BeTrue();
            return ticks;
        }

        public int Hp => Info(Player).CharacterHp;
        public GameClient? EnemyOf(long id) => World.TryGetAggro(id, out var enemy, out _) ? enemy : null;

        public SkillPacketType[] Steps(GameClient? who = null) => Skills(who).Select(f => (SkillPacketType)f[31]).ToArray();

        public byte[][] Skills(GameClient? who = null) => _wires[who ?? Player].Sent
            .Where(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 401).ToArray();

        public byte[][] Hits(GameClient? who = null) => Skills(who)
            .Where(f => (SkillPacketType)f[31] is SkillPacketType.Fire or SkillPacketType.RegionFire)
            .SelectMany(f => Enumerable.Range(0, BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(55)))
                .Select(i => f.AsSpan(57 + i * 45, 45).ToArray())).ToArray();

        public void StateLanded(GameClient who, int state, uint? ticks = null, int times = 1) =>
            A.CallTo(() => Casts.ApplyMonsterState(who, state, A<int>._, A<uint>.That.Matches(t => ticks == null || t == ticks), Id))
                .MustHaveHappened(times, Times.Exactly);

        public void Dispose() => Effects.Dispose();
    }

    private static uint U32(byte[] hit, int at) => BinaryPrimitives.ReadUInt32LittleEndian(hit.AsSpan(at));
    private static float F32(byte[] hit, int at) => BinaryPrimitives.ReadSingleLittleEndian(hit.AsSpan(at));

    // ------------------------------------------------------------------------------------------------ the cast time

    [Test]
    public void The_blow_lands_at_the_end_of_the_casting_bar()
    {
        using var scene = new Scene(Row(101, cast: 2));

        scene.Cast().Should().BeGreaterThanOrEqualTo(200);

        scene.Hp.Should().Be(1000, "the bar is still filling");
        scene.Steps().Should().Equal(SkillPacketType.Casting);
        scene.Effects.Tick(Now + 199);
        scene.Hp.Should().Be(1000);
        scene.Effects.Tick(Now + 200);
        scene.Hp.Should().Be(900);
        scene.Steps().Should().Equal(SkillPacketType.Casting, SkillPacketType.Fire, SkillPacketType.Complete);
    }

    [Test]
    public void A_monster_killed_while_it_casts_strikes_nobody()
    {
        using var scene = new Scene(Row(101, cast: 2));
        scene.Cast();

        scene.World.Kill(scene.Id, DateTime.UtcNow.AddMinutes(1));
        scene.Effects.Tick(Now + 200);

        scene.Hp.Should().Be(1000);
        scene.Steps().Should().Equal(SkillPacketType.Casting);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_target_dead_or_gone_before_the_end_is_spared(bool dead)
    {
        using var scene = new Scene(Row(101, state: 4001, cast: 2));
        scene.Cast();
        if (dead) Scene.Info(scene.Player).CharacterHp = 0; else Scene.Info(scene.Player).Layer = 3;

        scene.Effects.Tick(Now + 200);

        A.CallTo(() => scene.Combat.DamagePlayer(A<GameClient>._, A<int>._, A<long>._, A<bool>._)).MustNotHaveHappened();
        A.CallTo(() => scene.Casts.ApplyMonsterState(A<GameClient>._, A<int>._, A<int>._, A<uint>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public void A_monster_casts_one_skill_at_a_time()
    {
        using var scene = new Scene(Row(101, cast: 2));
        scene.Cast();

        scene.Service.TryCast(scene.Player, scene.Id, 0x40000000 + Target, Now + 50, out var wait).Should().BeTrue("it is busy");

        wait.Should().BeGreaterThan(0);
        scene.Steps().Should().Equal(SkillPacketType.Casting);
    }

    // ------------------------------------------------------------------------------------------- the state of a blow

    [Test]
    public void A_blow_also_puts_the_state_of_its_skill()
    {
        using var scene = new Scene(Row(101, state: 4001));

        scene.Cast();

        scene.Hp.Should().Be(900);
        scene.StateLanded(scene.Player, 4001, 1000);
        scene.Hits().Select(h => (SkillHitType)h[0]).Should().Equal(SkillHitType.Damage, SkillHitType.Result);
    }

    [Test]
    public void A_missed_blow_puts_no_state()
    {
        using var scene = new Scene(Row(101, state: 4001)) { Flags = HitFlags.Miss };

        scene.Cast();

        scene.StateLanded(scene.Player, 4001, times: 0);
    }

    [TestCase(30, 1)]
    [TestCase(31, 0)]
    public void The_state_of_a_blow_lands_on_the_chance_of_its_skill(int roll, int times)
    {
        using var scene = new Scene(Row(101, state: 4001, chance: 30));
        scene.Dice.Roll = roll;

        // The dice also picks the skill, whose probability is one.
        scene.Cast();

        scene.Hp.Should().Be(900, "the blow itself always lands");
        scene.StateLanded(scene.Player, 4001, times: times);
    }

    [Test]
    public void An_immortal_player_takes_no_state()
    {
        using var scene = new Scene(Row(101, state: 4001));
        Scene.Info(scene.Player).IsImmortal = true;

        scene.Cast();

        scene.StateLanded(scene.Player, 4001, times: 0);
    }

    // --------------------------------------------------------------------------------------------- states around one

    [Test]
    public void A_region_state_reaches_every_living_player_around_the_target()
    {
        using var scene = new Scene(Row(302, state: 4001, vars: new[] { (5, 5m) }));
        var beside = scene.Enter(2, 250);
        var far = scene.Enter(3, 270);
        var dead = scene.Enter(4, 210, hp: 0);
        var elsewhere = scene.Enter(5, 200, layer: 1);

        scene.Cast();

        scene.StateLanded(scene.Player, 4001);
        scene.StateLanded(beside, 4001);
        scene.StateLanded(far, 4001, times: 0);
        scene.StateLanded(dead, 4001, times: 0);
        scene.StateLanded(elsewhere, 4001, times: 0);
        scene.Hits(beside).Select(h => U32(h, 1)).Should().BeEquivalentTo(new[] { Target, 2u });
    }

    [Test]
    public void A_region_state_that_draws_one_puts_the_same_on_everybody()
    {
        using var scene = new Scene(Row(302, state: 4001, vars: new[] { (0, 4002m), (1, 4003m), (5, 5m), (7, 1m) }));
        var beside = scene.Enter(2, 220);
        scene.Dice.Roll = 1;

        scene.Cast();

        foreach (var player in new[] { scene.Player, beside })
        {
            scene.StateLanded(player, 4001, times: 0);
            scene.StateLanded(player, 4002);
            scene.StateLanded(player, 4003, times: 0);
        }
    }

    [Test]
    public void Several_blows_at_once_stop_with_the_target()
    {
        using var scene = new Scene(Row(102, vars: new[] { (0, 300m), (2, 5m) }));

        scene.Cast();

        scene.Hp.Should().Be(0);
        scene.Hits().Should().HaveCount(3, "400 each, on 1000 HP");
    }

    // ------------------------------------------------------------------------------------------------- what it calls

    [Test]
    public void Reinforcements_share_the_enemy_and_leave_when_their_time_is_over()
    {
        using var scene = new Scene(Row(2, harmful: false, vars: new[] { (0, (decimal)Minion), (1, 2m), (3, 1m), (4, 3000m) }));
        scene.World.SetAggro(scene.Id, scene.Player);
        var before = ServerClock.Now;

        scene.Cast();

        var called = Scene.Info(scene.Player).SpawnedMonsters.Keys.Where(id => id != scene.Id).ToArray();
        called.Should().HaveCount(2, "the player beside sees them come");
        called.Should().OnlyContain(id => scene.EnemyOf(id) == scene.Player);
        scene.World.RemoveExpired(unchecked(before + 2999)).Should().BeEmpty();
        scene.World.RemoveExpired(unchecked(ServerClock.Now + 3000)).Should().BeEquivalentTo(called);
        called.Should().OnlyContain(id => !scene.World.IsAlive(id));
    }

    [Test]
    public void Reinforcements_without_a_time_stay_and_may_come_without_an_enemy()
    {
        using var scene = new Scene(Row(2, harmful: false, vars: new[] { (0, (decimal)Minion), (1, 1m), (6, (decimal)Minion), (7, 1m) }));
        scene.World.SetAggro(scene.Id, scene.Player);

        scene.Cast();

        var called = Scene.Info(scene.Player).SpawnedMonsters.Keys.Where(id => id != scene.Id).ToArray();
        called.Should().HaveCount(2, "two waves of one");
        called.Should().OnlyContain(id => scene.EnemyOf(id) == null);
        scene.World.RemoveExpired(unchecked(ServerClock.Now + 1_000_000)).Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------------------------- what it breaks

    [Test]
    public void A_cast_breaker_puts_its_state_only_on_a_cast_it_broke()
    {
        var row = Row(304, vars: new[] { (0, 2m), (1, 100m), (4, 4001m), (5, 1m), (8, 3m), (11, 100m) });
        using (var idle = new Scene(row))
        {
            idle.Cast();
            idle.StateLanded(idle.Player, 4001, times: 0);
        }

        using var scene = new Scene(row);
        A.CallTo(() => scene.Casts.BreakCast(scene.Player, 2)).Returns(true);
        scene.Cast();
        scene.StateLanded(scene.Player, 4001, 300);
    }

    [Test]
    public void Mana_burning_ignores_the_defence_and_takes_the_mana()
    {
        using var scene = new Scene(Row(237, vars: new[] { (0, 50m), (1, 10m), (3, 100m) }));
        A.CallTo(() => scene.Casts.BurnMana(scene.Player, 60)).Returns(60);

        scene.Cast();

        scene.Ignored.Should().Be(HitIgnore.Defence);
        scene.Hp.Should().Be(900);
        A.CallTo(() => scene.Casts.BurnMana(scene.Player, 60)).MustHaveHappenedOnceExactly();
        var burnt = scene.Hits().Single(h => (SkillHitType)h[0] == SkillHitType.AddMp);
        BinaryPrimitives.ReadInt32LittleEndian(burnt.AsSpan(9)).Should().Be(-60);
    }

    // ------------------------------------------------------------------------------------------------ what it moves

    [TestCase(HitFlags.None, 1)]
    [TestCase(HitFlags.Miss, 0)]
    [TestCase(HitFlags.Block, 0)]
    public void Only_a_blow_that_lands_pushes_its_target(HitFlags flags, int times)
    {
        using var scene = new Scene(Row(30006, vars: new[] { (0, 1m), (8, 5m), (10, 1m) })) { Flags = flags };
        A.CallTo(() => scene.Casts.PushFromMonster(scene.Player, scene.Id, A<float>._, A<uint>._, A<uint>._)).Returns((260f, 100f));

        scene.Cast();

        A.CallTo(() => scene.Casts.PushFromMonster(scene.Player, scene.Id, 60f, 100u, Now)).MustHaveHappened(times, Times.Exactly);
        scene.Hits().Count(h => (SkillHitType)h[0] == SkillHitType.DamageWithKnockBack && F32(h, 32) == 260f).Should().Be(times);
    }

    [Test]
    public void A_rush_runs_first_and_strikes_where_it_ends()
    {
        using var scene = new Scene(Row(151));

        scene.Cast();

        var run = scene.Hits().Should().ContainSingle().Subject;
        ((SkillHitType)run[0]).Should().Be(SkillHitType.Rush);
        run[5].Should().Be(1);
        F32(run, 6).Should().BeInRange(150, 199, "it stops against its target");
        scene.Hp.Should().Be(1000, "it still runs");

        scene.Effects.Tick(Now + 1000);

        scene.Hp.Should().BeLessThan(1000);
        scene.World.GetPosition(scene.Id).X.Should().BeApproximately(F32(run, 6), 0.01f);
        scene.Steps().Should().Equal(SkillPacketType.Casting, SkillPacketType.Fire, SkillPacketType.Fire, SkillPacketType.Complete);
    }

    [Test]
    public void A_rush_against_a_target_it_already_touches_fails()
    {
        using var scene = new Scene(Row(151));
        Scene.Info(scene.Player).Rebase(105, 100, Now);

        scene.Cast();
        scene.Effects.Tick(Now + 1000);

        scene.Hits().Should().ContainSingle().Which[5].Should().Be(0);
        scene.Hp.Should().Be(1000);
    }

    // ------------------------------------------------------------------------------------------------ on the monster

    [Test]
    public void A_heal_also_puts_its_own_state_on_the_monster()
    {
        using var scene = new Scene(Row(501, harmful: false, state: 4002, vars: new[] { (2, 300m) }));
        scene.World.ApplyDamage(scene.Id, 500);

        scene.Cast();

        scene.World.GetHp(scene.Id).Should().Be(800);
        scene.World.GetStates(scene.Id).Select(s => s.StateId).Should().Equal(4002);
    }
}
