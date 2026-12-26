using System;
using System.Collections.Generic;
using System.Linq;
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
/// The official group aggro (<c>StructMonster::processFirstAttack</c>): a monster with
/// <c>f_group_first_attack</c> that takes a player on sight gives it to the monsters of its
/// <c>monster_group</c> within its range.
/// </summary>
[TestFixture]
public class GroupAggroTests
{
    private static MonsterWorldState World()
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll()).Returns(new[]
        {
            new MonsterResourceEntity { Id = 2101, Level = 1, Hp = 80, FirstAttack = 1, GroupFirstAttack = 1, MonsterGroup = 7, VisibleRange = 10 },
            new MonsterResourceEntity { Id = 2102, Level = 1, Hp = 80, MonsterGroup = 7, VisibleRange = 10 },
            new MonsterResourceEntity { Id = 2103, Level = 1, Hp = 80, MonsterGroup = 8, VisibleRange = 10 }
        });
        return new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
        {
            Spawns =
            {
                new MonsterSpawnPoint { MonsterId = 2101, X = 0, Y = 0, Count = 1, Radius = 0 },
                new MonsterSpawnPoint { MonsterId = 2102, X = 50, Y = 0, Count = 1, Radius = 0 },
                new MonsterSpawnPoint { MonsterId = 2103, X = 60, Y = 0, Count = 1, Radius = 0 },
                new MonsterSpawnPoint { MonsterId = 2102, X = 500, Y = 0, Count = 1, Radius = 0 }
            }
        }));
    }

    private static MonsterInstance Find(MonsterWorldState world, int monsterId, float x)
        => world.WithinRange(0, 0, 2000).Single(i => i.MonsterId == monsterId && Math.Abs(i.X - x) < 1);

    [Test]
    public void TheLeaderRalliesOnlyItsGroupWithinItsRange()
    {
        var world = World();
        var leader = Find(world, 2101, 0);
        var near = Find(world, 2102, 50);
        var otherGroup = Find(world, 2103, 60);
        var far = Find(world, 2102, 500);
        var enemy = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var visible = new[] { leader.InstanceId, near.InstanceId, otherGroup.InstanceId, far.InstanceId };

        world.SetAggro(leader.InstanceId, enemy);
        var rallied = world.RallyGroup(leader, visible, enemy);

        rallied.Should().Be(1);
        world.SnapshotAggro().Select(a => a.InstanceId).Should()
            .BeEquivalentTo(new[] { leader.InstanceId, near.InstanceId });
    }

    private static (MonsterWorldState World, MonsterInstance[] Monsters, GameClient Enemy) Revengers()
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll()).Returns(new[]
        {
            new MonsterResourceEntity { Id = 1, Level = 1, Hp = 80, ResponseRace = 1, ResponseCasting = 1, MonsterGroup = 7, VisibleRange = 10 },
            new MonsterResourceEntity { Id = 2, Level = 1, Hp = 80, MonsterGroup = 7, VisibleRange = 10 },
            new MonsterResourceEntity { Id = 3, Level = 1, Hp = 80, MonsterGroup = 8, VisibleRange = 10, ResponseBattle = 1 }
        });
        MonsterSpawnPoint At(int id, float x) => new() { MonsterId = id, X = (int)x, Y = 0, Count = 1, Radius = 0 };
        var world = new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
            { Spawns = { At(1, 0), At(2, 90), At(2, 100), At(2, 60), At(3, 50), At(3, 300) } }));
        var monsters = new[] { (1, 0f), (2, 90f), (2, 100f), (2, 60f), (3, 50f), (3, 300f) }.Select(m => Find(world, m.Item1, m.Item2)).ToArray();
        var enemy = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        // The one at 60 is not in the view of the enemy.
        foreach (var monster in monsters.Where((_, i) => i != 3)) StorageTestHarness.Session(enemy).SpawnedMonsters[monster.InstanceId] = (uint)monster.InstanceId + 1;
        return (world, monsters, enemy);
    }

    /// <summary><c>f_response_race</c>: four fifths of the sight, so 96 units here.</summary>
    [TestCase(false)] [TestCase(true)]
    public void AStruckMonsterCallsItsKin(bool byASummon)
    {
        var (world, monsters, enemy) = Revengers();
        if (byASummon) world.AddSummonHate(monsters[0].InstanceId, enemy, 99, 40);
        else world.AddHate(monsters[0].InstanceId, enemy, 40);

        world.SnapshotAggro().Select(a => a.InstanceId).Should().BeEquivalentTo(new[] { monsters[0].InstanceId, monsters[1].InstanceId });
        world.GetHate(monsters[1].InstanceId, enemy).Should().Be(40);

        world.AddHate(monsters[2].InstanceId, enemy, 1);
        world.GetHate(monsters[1].InstanceId, enemy).Should().Be(40, "this one calls nobody");
    }

    [Test]
    public void AggroOnSightCallsNobodyByItself()
    {
        var (world, monsters, enemy) = Revengers();
        world.AddHate(monsters[0].InstanceId, enemy, 1, alone: true);
        world.SnapshotAggro().Should().ContainSingle();
    }

    [Test]
    public void ASpellBeingCastIsAnswered()
    {
        var (world, monsters, enemy) = Revengers();
        world.AnswerCast(monsters[1].InstanceId, enemy);
        world.SnapshotAggro().Should().BeEmpty("no f_response_casting");
        world.AnswerCast(monsters[0].InstanceId, enemy);
        world.SnapshotAggro().Should().HaveCount(2, "the target and its kin");
    }

    [Test]
    public void AnIdleMonsterJoinsTheFightItSees()
    {
        var (world, monsters, enemy) = Revengers();
        var seen = monsters.Select(m => m.InstanceId).ToArray();
        world.AddHate(monsters[2].InstanceId, enemy, 10);
        world.JoinBattles(seen);
        world.SnapshotAggro().Should().ContainSingle("it has not struck yet");

        world.SetNextAttack(monsters[2].InstanceId, 500);
        world.JoinBattles(seen);
        world.SnapshotAggro().Select(a => a.InstanceId).Should().BeEquivalentTo(new[] { monsters[2].InstanceId, monsters[4].InstanceId });
    }

    [Test]
    public void AMonsterWithoutTheFlagRalliesNobody()
    {
        var world = World();
        var follower = Find(world, 2102, 50);
        var enemy = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));

        world.RallyGroup(follower, new[] { Find(world, 2101, 0).InstanceId }, enemy).Should().Be(0);
        world.SnapshotAggro().Should().BeEmpty();
    }

    [Test]
    public void TheRuleNeedsTheSameNonZeroGroupAndTheRange()
    {
        var leader = new MonsterInstance(1, 1, 0, 0, 0, 1, 80, 0, 0, true, 10, 10, 0, 1, 1, 0, 0,
            MonsterGroup: 7, GroupFirstAttack: true);
        var member = leader with { InstanceId = 2, GroupFirstAttack = false };

        MonsterAiRules.JoinsGroupAttack(leader, 0, 0, member, 120, 0).Should().BeTrue("12 × visible_range");
        MonsterAiRules.JoinsGroupAttack(leader, 0, 0, member, 121, 0).Should().BeFalse();
        MonsterAiRules.JoinsGroupAttack(leader, 0, 0, member with { MonsterGroup = 8 }, 10, 0).Should().BeFalse();
        MonsterAiRules.JoinsGroupAttack(leader with { MonsterGroup = 0 }, 0, 0, member with { MonsterGroup = 0 }, 10, 0)
            .Should().BeFalse("group 0 is no group");
        MonsterAiRules.JoinsGroupAttack(leader, 0, 0, leader, 0, 0).Should().BeFalse();
    }
}
