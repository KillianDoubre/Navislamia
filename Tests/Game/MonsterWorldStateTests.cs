using System;
using System.Collections.Generic;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;

namespace Tests.Game;

[TestFixture]
public class MonsterWorldStateTests
{
    private const long InstanceId = 0;

    private static MonsterWorldState BuildState(int hp, int firstAttack = 0, int fightType = 0)
    {
        var options = new MonsterSpawnOptions
        {
            Spawns = { new MonsterSpawnPoint { MonsterId = 2101, X = 1000, Y = 2000, Count = 1, Radius = 0 } }
        };
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll())
            .Returns(new[]
            {
                // Max HP is the hp column plus 20 per level (MonsterCombatStats): the instance gets exactly `hp`.
                new MonsterResourceEntity
                {
                    Id = 2101, Level = 5, Hp = hp - 20 * 5, Race = 1, FirstAttack = firstAttack,
                    FightType = fightType
                }
            });

        return new MonsterWorldState(repository, Options.Create(options));
    }

    [Test]
    public void ApplyDamage_ReducesHp_AndClampsAtZero()
    {
        var state = BuildState(100);

        state.ApplyDamage(InstanceId, 30).Should().Be(70);
        state.ApplyDamage(InstanceId, 100).Should().Be(0);
        state.GetHp(InstanceId).Should().Be(0);
    }

    [Test]
    public void NewInstance_IsAlive_WithFullHp()
    {
        var state = BuildState(250);

        state.IsAlive(InstanceId).Should().BeTrue();
        state.GetHp(InstanceId).Should().Be(250);
    }

    [Test]
    public void Kill_ThenCollectRespawns_RestoresFullHp_AfterDeadline()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;
        state.ApplyDamage(InstanceId, 100);
        state.Kill(InstanceId, now.AddSeconds(10));

        state.IsAlive(InstanceId).Should().BeFalse();
        state.CollectRespawns(now).Should().BeEmpty();
        state.IsAlive(InstanceId).Should().BeFalse();

        state.CollectRespawns(now.AddSeconds(11)).Should().Contain(InstanceId);
        state.IsAlive(InstanceId).Should().BeTrue();
        state.GetHp(InstanceId).Should().Be(100);
    }

    [Test]
    public void GetPosition_DefaultsToSpawnOrigin()
    {
        var state = BuildState(100);

        state.GetPosition(InstanceId).Should().Be((1000f, 2000f));
    }

    private const byte WanderSpeed = 25;

    [Test]
    public void TryBeginWander_SchedulesOnFirstSight_ThenPicksADestinationWithinRadius()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;

        state.TryBeginWander(InstanceId, now, WanderSpeed, out _).Should().BeFalse();

        state.TryBeginWander(InstanceId, now.AddSeconds(15), WanderSpeed, out var order).Should().BeTrue();
        Distance((order.DestX, order.DestY), (1000f, 2000f)).Should().BeLessThanOrEqualTo(150f);
        // The monster starts at its origin and interpolates toward the destination over time, so it is
        // still near the origin the instant the move begins — it does not teleport to the destination.
        Distance(state.GetPosition(InstanceId), (1000f, 2000f)).Should().BeLessThanOrEqualTo(1f);
    }

    [TestCase(MonsterFightType.Trap, Description = "a town's training scarecrow")]
    [TestCase(MonsterFightType.NotMovable)]
    [TestCase(MonsterFightType.ImmortalDummy)]
    public void A_monster_that_cannot_walk_never_wanders(int fightType)
    {
        var state = BuildState(100, fightType: fightType);
        var now = DateTime.UtcNow;

        state.TryBeginWander(InstanceId, now, WanderSpeed, out _).Should().BeFalse();
        state.TryBeginWander(InstanceId, now.AddSeconds(15), WanderSpeed, out _).Should().BeFalse();
        state.GetPosition(InstanceId).Should().Be((1000f, 2000f));
    }

    [TestCase(MonsterFightType.Normal, true, true)]
    [TestCase(MonsterFightType.Environment, false, true)]
    [TestCase(MonsterFightType.DungeonConnector, false, false)]
    [TestCase(MonsterFightType.Boss, true, true)]
    [TestCase(MonsterFightType.Agent, true, true)]
    [TestCase(MonsterFightType.AutoTrap, false, false)]
    [TestCase(MonsterFightType.Trap, false, false)]
    [TestCase(MonsterFightType.NotMovable, true, false)]
    [TestCase(MonsterFightType.Runaway, false, true)]
    [TestCase(MonsterFightType.ImmortalDummy, false, false)]
    public void Fight_type_rules_are_StructMonster_IsAttackable_and_IsMovable(int fightType, bool attacks, bool walks)
    {
        MonsterFightType.CanAttack(fightType).Should().Be(attacks);
        MonsterFightType.IsMovable(fightType).Should().Be(walks);
    }

    [Test]
    public void TryBeginWander_ReturnsFalse_ForDeadInstance()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;
        state.Kill(InstanceId, now.AddSeconds(10));

        state.TryBeginWander(InstanceId, now.AddSeconds(20), WanderSpeed, out _).Should().BeFalse();
    }

    [Test]
    public void Respawn_ReturnsMonsterToOrigin()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;
        state.TryBeginWander(InstanceId, now, WanderSpeed, out _);
        state.TryBeginWander(InstanceId, now.AddSeconds(15), WanderSpeed, out _).Should().BeTrue();

        state.Kill(InstanceId, now.AddSeconds(16));
        state.CollectRespawns(now.AddSeconds(17));

        state.GetPosition(InstanceId).Should().Be((1000f, 2000f));
    }

    [Test]
    public void BeginMove_RecordsTheDestinationAndIsMoving()
    {
        var state = BuildState(100);

        var order = state.BeginMove(InstanceId, 1500f, 2000f, WanderSpeed);

        order.DestX.Should().Be(1500f);
        state.TryGetMoveDestination(InstanceId, out var dx, out var dy).Should().BeTrue();
        (dx, dy).Should().Be((1500f, 2000f));
        state.IsMoving(InstanceId).Should().BeTrue("a 500-unit move at speed 25 takes ~6 s");
    }

    [Test]
    public void Aggro_RemembersThePreAggroPosition_AndClearAggroHome()
    {
        var state = BuildState(100);
        var client = Client();

        // Origin is (1000, 2000); acquire from there.
        state.SetAggro(InstanceId, client);

        state.TryGetAggroHome(InstanceId, out var hx, out var hy).Should().BeTrue();
        (hx, hy).Should().Be((1000f, 2000f), "the monster returns to where it was when it aggroed");
    }

    [Test]
    public void CollectAcquireCandidates_KeepsOnlyAggressiveLiveMonstersOutOfCombat()
    {
        var state = BuildState(100, firstAttack: 1);
        var candidates = new List<(MonsterInstance Instance, float X, float Y)>();

        state.CollectAcquireCandidates(new[] { InstanceId, 999L }, candidates);
        candidates.Should().ContainSingle();
        candidates[0].Instance.InstanceId.Should().Be(InstanceId);
        (candidates[0].X, candidates[0].Y).Should().Be((1000f, 2000f));

        state.SetAggro(InstanceId, Client());
        state.CollectAcquireCandidates(new[] { InstanceId }, candidates);
        candidates.Should().BeEmpty("a monster already in combat acquires nothing");

        state.ClearAggro(InstanceId);
        state.Kill(InstanceId, DateTime.UtcNow.AddSeconds(10));
        state.CollectAcquireCandidates(new[] { InstanceId }, candidates);
        candidates.Should().BeEmpty("a corpse acquires nothing");
    }

    [Test]
    public void CollectAcquireCandidates_SkipsAPassiveMonster()
    {
        var state = BuildState(100, firstAttack: 0);
        var candidates = new List<(MonsterInstance Instance, float X, float Y)>();

        state.CollectAcquireCandidates(new[] { InstanceId }, candidates);

        candidates.Should().BeEmpty();
    }

    // The aggro state machine only uses a client as an identity reference, so an uninitialised
    // instance is enough and avoids GameClient's socket/network constructor.
    private static GameClient Client() =>
        (GameClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GameClient));

    [Test]
    public void AnAggroedMonster_DoesNotWander()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;

        state.SetAggro(InstanceId, Client());

        state.TryBeginWander(InstanceId, now.AddSeconds(15), WanderSpeed, out _).Should().BeFalse();
    }

    [Test]
    public void Kill_ClearsAggro()
    {
        var state = BuildState(100);

        state.SetAggro(InstanceId, Client());
        state.Kill(InstanceId, DateTime.UtcNow.AddSeconds(10));

        state.TryGetAggro(InstanceId, out _, out _).Should().BeFalse();
    }

    [Test]
    public void SetAggro_KeepsTheAttackCooldown_WhenTheSameClientReaggros()
    {
        var state = BuildState(100);
        var client = Client();

        state.SetAggro(InstanceId, client);
        state.SetNextAttack(InstanceId, 5000);
        state.SetAggro(InstanceId, client);

        state.TryGetAggro(InstanceId, out _, out var nextAttack).Should().BeTrue();
        nextAttack.Should().Be(5000, "retaliation must not reset an in-progress swing timer");
    }

    [Test]
    public void ClearAggroFor_DropsOnlyTheLeavingClientsTargets()
    {
        var state = BuildState(100);
        var leaving = Client();

        state.SetAggro(InstanceId, leaving);

        state.ClearAggroFor(leaving).Should().Contain(InstanceId);
        state.TryGetAggro(InstanceId, out _, out _).Should().BeFalse();
    }

    [Test]
    public void StopMove_FreezesTheMonsterAndEndsMovement()
    {
        var state = BuildState(100);
        state.BeginMove(InstanceId, 5000f, 6000f, 25);
        state.IsMoving(InstanceId).Should().BeTrue();

        var (x, y) = state.StopMove(InstanceId);

        state.IsMoving(InstanceId).Should().BeFalse("a stopped monster stands still to attack");
        state.GetPosition(InstanceId).Should().Be((x, y));
    }

    [Test]
    public void ReturnHome_SuppressesWanderUntilTheMonsterArrives()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;
        // Make wander eligible: schedule and pass its first deadline.
        state.TryBeginWander(InstanceId, now, 25, out _);

        state.ReturnHome(InstanceId, 9000f, 9000f, 80);
        state.IsInvincible(InstanceId).Should().BeFalse("it only lost its target");

        // While still walking home (a long move), wander is refused so the return is not hijacked.
        state.TryBeginWander(InstanceId, now.AddSeconds(30), 25, out _)
            .Should().BeFalse("a monster walking home must not be pulled into a wander");
    }

    [Test]
    public void TryBeginWander_WaitsAtLeastTwoSecondsAfterFirstSightForClientModelLoading()
    {
        var state = BuildState(100);
        var now = DateTime.UtcNow;

        state.TryBeginWander(InstanceId, now, WanderSpeed, out _).Should().BeFalse();
        state.TryBeginWander(InstanceId, now.AddMilliseconds(2000), WanderSpeed, out _)
            .Should().BeFalse("a newly seen monster waits for client .cob loading before its first move");
        state.TryBeginWander(InstanceId, now.AddSeconds(7), WanderSpeed, out _).Should().BeTrue();
    }

    [Test]
    public void SetMovableAt_BlocksMovementUntilSwingLockClearsAndResetsOnDeath()
    {
        var state = BuildState(100);

        state.CanMove(InstanceId, 1000).Should().BeTrue();
        state.SetMovableAt(InstanceId, 1050);
        state.CanMove(InstanceId, 1049).Should().BeFalse();
        state.CanMove(InstanceId, 1050).Should().BeTrue();

        state.SetMovableAt(InstanceId, 2000);
        state.Kill(InstanceId, DateTime.UtcNow.AddSeconds(10));
        state.CanMove(InstanceId, 1500).Should().BeTrue("death clears the swing move lock");
    }

    private static float Distance((float X, float Y) a, (float X, float Y) b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return (float)System.Math.Sqrt(dx * dx + dy * dy);
    }

    [Test]
    public void Of_two_states_of_a_group_a_monster_keeps_the_stronger()
    {
        var world = BuildState(100);
        var rules = new Dictionary<int, StateRule>
        {
            [1] = StateRule.None with { StateId = 1, DuplicateGroups = new[] { 21 } },
            [2] = StateRule.None with { StateId = 2, DuplicateGroups = new[] { 21 } },
            [3] = StateRule.None with { StateId = 3 }
        };
        bool Add(int state, int level, uint end, out ActiveBuff applied, out IReadOnlyList<ActiveBuff> removed) =>
            world.TryAddState(InstanceId, state, 0, level, 0, end, rules[state], id => rules[id], out applied, out removed);

        Add(1, 5, 1000, out var first, out _).Should().BeTrue();
        Add(3, 1, 1000, out _, out _).Should().BeTrue();
        Add(2, 4, 9000, out _, out var none).Should().BeFalse("a weaker one of the same group");
        none.Should().BeEmpty();
        Add(1, 5, 500, out _, out _).Should().BeFalse("the one in place lasts longer");

        Add(1, 5, 2000, out var refreshed, out none).Should().BeTrue();
        (refreshed.StateHandle, refreshed.EndTick).Should().Be((first.StateHandle, 2000u), "the same state goes on under its handle");
        none.Should().BeEmpty();

        Add(2, 6, 1500, out var stronger, out var displaced).Should().BeTrue();
        displaced.Should().ContainSingle().Which.StateHandle.Should().Be(first.StateHandle);
        stronger.StateHandle.Should().NotBe(first.StateHandle);
        world.GetStates(InstanceId).Select(s => s.StateId).Should().BeEquivalentTo(new[] { 3, 2 });
    }

    /// <summary>comeBackHome( true ): pulled past its chase range, it cannot be struck until it is home.</summary>
    [Test]
    public void A_monster_led_too_far_is_out_of_reach_on_its_way_home()
    {
        var state = BuildState(100);
        state.ReturnHome(InstanceId, 9000f, 9000f, 80, invincible: true);
        state.IsInvincible(InstanceId).Should().BeTrue();
        state.StopMove(InstanceId);
        state.IsInvincible(InstanceId).Should().BeFalse("it stands");
        state.ReturnHome(InstanceId, 9000f, 9000f, 80, invincible: true);
        state.ReturnHome(InstanceId, 9000f, 9000f, 80);
        state.IsInvincible(InstanceId).Should().BeFalse();
    }
}
