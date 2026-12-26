using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>
/// The patrols (<c>StructRoamer</c>). They run on the server's own clock: their legs are a few units long, a few
/// hundredths of a second.
/// </summary>
[TestFixture]
public class PatrolTests
{
    private const int Leader = 2101, Guard = 2102, Loner = 2103;
    private const byte Fast = 200;

    private static MonsterRoamingGroup Patrol(int hateType = 2, bool round = false, uint respawn = 0, bool heals = false,
        params (float X, float Y)[] points) => new()
    {
        Id = 1, Speed = Fast, HateType = hateType, Round = round, RespawnTicks = respawn, HealsOnReturn = heals,
        Points = (points.Length > 0 ? points : new[] { (1000f, 1000f), (1100f, 1000f) })
            .Select(p => new MonsterRoamingPoint { X = p.Item1, Y = p.Item2 }).ToList(),
        Members =
        {
            new MonsterRoamingMember { MonsterId = Leader },
            new MonsterRoamingMember { MonsterId = Guard, Angle = 0, Distance = 20 }
        }
    };

    private static MonsterWorldState World(params MonsterRoamingGroup[] groups) => World(groups, Array.Empty<MonsterWalker>());

    private static MonsterWorldState World(MonsterRoamingGroup[] groups, params MonsterWalker[] walkers)
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        var known = new[]
        {
            new MonsterResourceEntity { Id = Leader, Level = 1, Hp = 80, ChaseRange = 10 },
            new MonsterResourceEntity { Id = Guard, Level = 1, Hp = 80, ChaseRange = 10 },
            new MonsterResourceEntity { Id = Loner, Level = 1, Hp = 80, ChaseRange = 10, RunSpeed = 1700 }
        };
        A.CallTo(() => repository.GetAll())
            .Returns(known);
        var roaming = new MonsterRoamingOptions();
        roaming.Groups.AddRange(groups);
        roaming.Walkers.AddRange(walkers);
        return new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions()), roaming: Options.Create(roaming));
    }

    private static (long Leader, long Guard) Members(MonsterWorldState world)
    {
        var all = world.WithinRange(1000, 1000, 500, 0);
        return (all.Single(m => m.MonsterId == Leader).InstanceId, all.Single(m => m.MonsterId == Guard).InstanceId);
    }

    private static GameClient Player() =>
        StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));

    /// <summary>Turns the patrol's clock until <paramref name="done"/>, and keeps every walk that began.</summary>
    private static List<(long Id, MoveOrder Move)> Walk(MonsterWorldState world, Func<List<(long Id, MoveOrder Move)>, bool> done)
    {
        var walks = new List<(long, MoveOrder)>();
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!done(walks))
        {
            DateTime.UtcNow.Should().BeBefore(limit, "the patrol should have got there");
            var moves = new Dictionary<long, MoveOrder>();
            world.AdvancePatrols(moves);
            walks.AddRange(moves.Select(m => (m.Key, m.Value)));
            Thread.Sleep(5);
        }

        return walks;
    }

    private static void At(MonsterWorldState world, long id, float x, float y)
    {
        var (mx, my) = world.GetPosition(id);
        mx.Should().BeApproximately(x, 1.5f);
        my.Should().BeApproximately(y, 1.5f);
    }

    [Test]
    public void A_patrol_stands_in_formation_facing_its_next_point()
    {
        var world = World(Patrol());
        var (leader, guard) = Members(world);

        At(world, leader, 1000, 1000);
        At(world, guard, 980, 1000);
        world.IsAlive(guard).Should().BeTrue();
        world.TryGetInstance(leader, out var instance).Should().BeTrue();
        instance.MonsterId.Should().Be(Leader);
        world.TryBeginWander(leader, DateTime.UtcNow.AddHours(1), 17, out _).Should().BeFalse("a patrol does not stroll");
    }

    [Test]
    public void It_walks_to_its_last_point_turns_round_and_walks_back()
    {
        var world = World(Patrol());
        var (leader, guard) = Members(world);

        var walks = Walk(world, w => w.Count(m => m.Id == leader) >= 2);

        walks.Where(m => m.Id == leader).Select(m => (m.Move.DestX, m.Move.DestY)).Should().Equal((1100f, 1000f), (1000f, 1000f));
        var followed = walks.Where(m => m.Id == guard).Select(m => (X: MathF.Round(m.Move.DestX), m.Move.Speed)).ToArray();
        followed.Should().StartWith(new[] { (1080f, Fast), (1120f, byte.MaxValue), (1020f, Fast) },
            "it follows 20 units behind, and goes round its leader at one and a half times the speed at the turn");
    }

    [Test]
    public void A_round_patrol_goes_on_to_its_first_point()
    {
        var world = World(Patrol(round: true, points: new[] { (1000f, 1000f), (1050f, 1000f), (1050f, 1050f) }));
        var (leader, _) = Members(world);

        var walks = Walk(world, w => w.Count(m => m.Id == leader) >= 4);

        walks.Where(m => m.Id == leader).Take(4).Select(m => (m.Move.DestX, m.Move.DestY)).Should()
            .Equal((1050f, 1000f), (1050f, 1050f), (1000f, 1000f), (1050f, 1000f));
    }

    [Test]
    public void It_stops_for_a_fight_and_sets_off_again_after_it()
    {
        var world = World(Patrol(hateType: 1, points: new[] { (1000f, 1000f), (3000f, 1000f) }));
        var (leader, guard) = Members(world);
        Walk(world, w => w.Count > 0);
        var player = Player();
        Thread.Sleep(50);

        world.AddHate(leader, player, 10);
        // Its own first swing plants the one that fights.
        world.StopMove(leader);

        world.StopPausedPatrols().Should().Equal(guard);
        world.StopPausedPatrols().Should().BeEmpty("they are told once");
        world.SnapshotAggro().Select(a => a.InstanceId).Should().Equal(new[] { leader }, "each fights for itself");
        var stopped = world.GetPosition(guard);
        var moves = new Dictionary<long, MoveOrder>();
        Thread.Sleep(50);
        world.AdvancePatrols(moves);
        moves.Should().BeEmpty("the patrol waits for the one that fights");
        world.GetPosition(guard).Should().Be(stopped);

        world.ClearAggroFor(player);
        var walks = Walk(world, w => w.Any(m => m.Id == guard && m.Move.DestX > 2900));
        walks.Should().Contain(m => m.Id == leader && m.Move.DestX > 2900, "both go on to the point they were walking to");
    }

    [TestCase(1, 0, 0, TestName = "Each for itself")]
    [TestCase(2, 1, 1, TestName = "The first enemy is shared, not what follows")]
    [TestCase(4, 1, 51, TestName = "All the hate is shared")]
    public void Hate_goes_round_the_patrol_as_its_type_says(int type, int afterFirst, int afterSecond)
    {
        var world = World(Patrol(hateType: type));
        var (leader, guard) = Members(world);
        var player = Player();

        world.AddHate(leader, player, 10);
        var first = world.GetHate(guard, player);
        world.AddHate(leader, player, 50);

        world.GetHate(leader, player).Should().Be(60);
        first.Should().BeGreaterThanOrEqualTo(afterFirst);
        (world.GetHate(guard, player) - first).Should().Be(type == 4 ? 50 : 0);
        world.SnapshotAggro().Select(a => a.InstanceId).Should().HaveCount(type == 1 ? 1 : 2);
        if (type == 1) world.GetHate(guard, player).Should().Be(afterSecond);
    }

    [Test]
    public void A_summon_met_first_is_the_enemy_of_them_all()
    {
        var world = World(Patrol());
        var (leader, guard) = Members(world);
        var master = Player();

        world.AddSummonHate(leader, master, 7, 10);

        world.TryGetSummonFocus(guard, master, out var focus).Should().BeTrue();
        focus.Should().Be(7u);
    }

    [Test]
    public void The_dead_come_back_with_their_patrol_once_it_has_waited()
    {
        var world = World(Patrol(respawn: 30, heals: true));
        var (leader, guard) = Members(world);
        world.ApplyDamage(leader, 5);
        var wounded = world.GetHp(leader);
        world.TryKill(guard, DateTime.UtcNow);
        world.CollectRespawns(DateTime.UtcNow.AddHours(1)).Should().BeEmpty("its patrol decides, not the spawn delay");

        Walk(world, _ => world.CollectRespawns(DateTime.UtcNow).Contains(guard));

        world.IsAlive(guard).Should().BeTrue();
        world.GetHp(leader).Should().BeGreaterThan(wounded, "the survivors of this patrol heal when it sets off");
    }

    [Test]
    public void Without_a_delay_of_the_patrol_each_one_has_its_own_or_never_comes_back()
    {
        var patrol = Patrol();
        patrol.Members[0].RespawnTicks = 6000;
        var world = World(patrol);
        var (leader, guard) = Members(world);
        world.TryKill(leader, DateTime.UtcNow);
        world.TryKill(guard, DateTime.UtcNow);

        world.CollectRespawns(DateTime.UtcNow.AddSeconds(50)).Should().BeEmpty();
        world.CollectRespawns(DateTime.UtcNow.AddSeconds(70)).Should().Equal(leader);
        world.CollectRespawns(DateTime.UtcNow.AddYears(1)).Should().BeEmpty("the guard was only there once");
    }

    [Test]
    public void A_player_who_stands_still_is_told_when_a_patrol_comes_and_goes()
    {
        var world = World(Patrol(points: new[] { (1000f, 1000f), (1100f, 1000f) }));
        var client = Player();
        var info = StorageTestHarness.Session(client);
        (info.X, info.Y) = (1050, 1000);
        world.PatrolsCrossedView(info).Should().BeTrue("both members are in view and unknown");

        var spawns = new MonsterSpawnService(world);
        spawns.Sync(client);
        info.SpawnedMonsters.Should().HaveCount(2);
        world.PatrolsCrossedView(info).Should().BeFalse();

        info.X = 9000;
        world.PatrolsCrossedView(info).Should().BeFalse("the player left the patrol's country: its own walk synced it");
        info.X = 1100 + WorldVisibility.ViewRange - 20;
        world.PatrolsCrossedView(info).Should().BeTrue("it is known and now out of view");
        info.Layer = 3;
        world.PatrolsCrossedView(info).Should().BeFalse("another layer");
    }

    [Test]
    public void A_patrol_seen_on_the_way_goes_on_walking()
    {
        var world = World(Patrol(points: new[] { (1000f, 1000f), (3000f, 1000f) }));
        Walk(world, w => w.Count > 0);
        var client = Player();
        (StorageTestHarness.Session(client).X, StorageTestHarness.Session(client).Y) = (1000, 1000);

        new MonsterSpawnService(world).Sync(client);

        var sent = ((StorageTestHarness.FrameConnection)client.Connection).Sent;
        sent.Select(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4))).Should().Equal(3, 8, 3, 8);
        BinaryPrimitives.ReadUInt32LittleEndian(sent[1].AsSpan(11)).Should()
            .Be(BinaryPrimitives.ReadUInt32LittleEndian(sent[0].AsSpan(8)), "the walk is that of the monster that entered");
        BitConverter.ToSingle(sent[1], 19).Should().BeInRange(2980, 3000);
        sent[1][16].Should().Be(Fast);
    }

    private static (MonsterWorldState World, long Id) Alone(bool round, params (float X, float Y)[] points)
    {
        var world = World(Array.Empty<MonsterRoamingGroup>(), new MonsterWalker
        {
            Id = 1, MonsterId = Loner, X = 1000, Y = 1000, RespawnTicks = 3000, Round = round,
            Points = points.Select(p => new MonsterRoamingPoint { X = p.X, Y = p.Y }).ToList()
        });
        return (world, world.WithinRange(1000, 1000, 10, 0).Single().InstanceId);
    }

    private static (float X, float Y)[][] Routes(IEnumerable<(long Id, MoveOrder Move)> walks) =>
        walks.Select(w => (w.Move.Path ?? new[] { (w.Move.DestX, w.Move.DestY) }).ToArray()).ToArray();

    [Test]
    public void The_shipped_patrols_walk_at_the_official_pace()
    {
        using var file = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(Shipped()));
        var speeds = file.RootElement.GetProperty("MonsterRoamingCatalog").GetProperty("Groups").EnumerateArray()
            .Select(g => g.GetProperty("Speed").GetInt32()).ToArray();

        speeds.Should().HaveCount(457).And.OnlyContain(s => s >= 40 / 7 && s <= 90 / 7,
            "move_speed is 40 to 90 in the table, and onRoamingInfo divides it by 7");
    }

    private static string Shipped()
    {
        var folder = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (!System.IO.File.Exists(System.IO.Path.Combine(folder!.FullName, "Navislamia.sln"))) folder = folder.Parent;
        return System.IO.Path.Combine(folder.FullName, "DevConsole", "monster-roaming.73.json");
    }

    [Test]
    public void A_monster_with_a_route_walks_it_whole_then_back()
    {
        var (world, id) = Alone(false, (1000, 1000), (1050, 1000), (1050, 1050));

        var walks = Walk(world, w => w.Count >= 3);

        Routes(walks).Take(3).Should().BeEquivalentTo(new[]
        {
            new[] { (1050f, 1000f), (1050f, 1050f) },
            new[] { (1050f, 1000f), (1000f, 1000f) },
            new[] { (1050f, 1000f), (1050f, 1050f) }
        }, o => o.WithStrictOrdering(), "WAY_POINT_CIRCULAR is there and back, whatever its name says");
        walks.Should().OnlyContain(w => w.Id == id && w.Move.Speed == 1700 / 7);
        world.TryBeginWander(id, DateTime.UtcNow.AddHours(1), 17, out _).Should().BeFalse("it does not stroll");
    }

    [Test]
    public void A_round_route_goes_from_its_last_point_to_its_first()
    {
        var (world, _) = Alone(true, (1000, 1000), (1050, 1000), (1050, 1050));

        Routes(Walk(world, w => w.Count >= 2)).Take(2).Should().BeEquivalentTo(new[]
        {
            new[] { (1050f, 1000f), (1050f, 1050f) },
            new[] { (1000f, 1000f), (1050f, 1000f), (1050f, 1050f) }
        }, o => o.WithStrictOrdering());
    }

    [TestCase(false, 3000f)]
    [TestCase(true, 1100f)]
    public void After_a_fight_it_comes_back_where_it_was_and_goes_on_to_its_next_point(bool onTheWayBack, float next)
    {
        // A short leg then a long one: the fight breaks out on the long one.
        var (world, id) = onTheWayBack
            ? Alone(false, (1000, 1000), (1100, 1000), (3000, 1000), (3050, 1000))
            : Alone(false, (1000, 1000), (1050, 1000), (3000, 1000), (3050, 1000));
        var player = Player();
        if (onTheWayBack)
        {
            Walk(world, w => w.Count >= 2);
            Walk(world, _ => world.GetPosition(id).X < 2900);
        }
        else
        {
            Walk(world, _ => world.GetPosition(id).X > 1100);
        }

        world.AddHate(id, player, 10);
        var (homeX, homeY) = world.StopMove(id);
        world.TryGetAggroHome(id, out var x, out _).Should().BeTrue();
        // It runs 8 units per tick of the real clock, and a loaded machine takes a few ticks between these lines.
        x.Should().BeApproximately(homeX, 200);
        world.TryGetInstance(id, out var instance).Should().BeTrue();
        instance.X.Should().BeApproximately(homeX, 200, "its chase range is measured from there");
        world.StopPausedPatrols().Should().BeEmpty();
        var moves = new Dictionary<long, MoveOrder>();
        world.AdvancePatrols(moves);
        moves.Should().BeEmpty("it fights");

        world.BeginMove(id, homeX + 60, homeY, 200);
        Thread.Sleep(120);
        world.ClearAggroFor(player);
        world.ReturnHome(id, homeX, homeY, 200);
        world.AdvancePatrols(moves);
        moves.Should().BeEmpty("it walks home first");

        Routes(Walk(world, w => w.Count >= 1))[0][0].X.Should().Be(next);
    }

    [Test]
    public void A_dead_walker_starts_its_route_over_after_its_own_delay()
    {
        var (world, id) = Alone(false, (1000, 1000), (1050, 1000), (3000, 1000));
        Walk(world, _ => world.GetPosition(id).X > 1100);
        world.AddHate(id, Player(), 10);
        world.TryKill(id, DateTime.UtcNow);

        world.CollectRespawns(DateTime.UtcNow.AddSeconds(25)).Should().BeEmpty();
        world.CollectRespawns(DateTime.UtcNow.AddSeconds(31)).Should().Equal(id);

        At(world, id, 1000, 1000);
        Routes(Walk(world, w => w.Count >= 1))[0][0].Should().Be((1050f, 1000f));
    }

    [Test]
    public void Without_a_route_it_stands_and_each_layer_has_its_own()
    {
        var (world, id) = Alone(false);
        var moves = new Dictionary<long, MoveOrder>();
        world.AdvancePatrols(moves);

        moves.Should().BeEmpty();
        world.TryBeginWander(id, DateTime.UtcNow.AddHours(1), 17, out _).Should().BeFalse();
        world.EnsureChannelLayer(5, 2, 0, 0, 5000, 5000);
        world.WithinRange(1000, 1000, 10, 2).Should().ContainSingle();
        world.RemoveChannelLayer(5, 2);
        world.WithinRange(1000, 1000, 10, 2).Should().BeEmpty();
    }

    [Test]
    public void Each_layer_of_a_channel_has_its_own_patrols()
    {
        var world = World(Patrol());
        world.EnsureChannelLayer(5, 2, 0, 0, 5000, 5000);
        world.WithinRange(1000, 1000, 500, 2).Should().HaveCount(2);
        world.WithinRange(1000, 1000, 500, 0).Should().HaveCount(2);

        world.RemoveChannelLayer(5, 2);
        world.WithinRange(1000, 1000, 500, 2).Should().BeEmpty();
        world.WithinRange(1000, 1000, 500, 0).Should().HaveCount(2);
    }
}
