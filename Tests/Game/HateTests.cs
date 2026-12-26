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
/// The official hate list (<c>StructMonster::addHate</c>, <c>findNextEnemy</c>).
/// </summary>
[TestFixture]
public class HateTests
{
    private static (MonsterWorldState World, long Id) World()
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll()).Returns(new[]
        {
            new MonsterResourceEntity { Id = 2101, Level = 1, Hp = 80 }
        });
        var world = new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
        {
            Spawns = { new MonsterSpawnPoint { MonsterId = 2101, X = 0, Y = 0, Count = 1, Radius = 0 } }
        }));
        return (world, world.WithinRange(0, 0, 100).Single().InstanceId);
    }

    private static GameClient Player() =>
        StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));

    private static GameClient TargetOf(MonsterWorldState world, long id) =>
        world.SnapshotAggro().Single(a => a.InstanceId == id).Enemy;

    [Test]
    public void The_first_attacker_is_the_target_and_hate_accumulates()
    {
        var (world, id) = World();
        var a = Player();

        world.AddHate(id, a, 10);
        world.AddHate(id, a, 5);

        TargetOf(world, id).Should().BeSameAs(a);
        world.GetHate(id, a).Should().Be(15);
    }

    [Test]
    public void The_target_changes_only_when_another_enemy_hates_strictly_more()
    {
        var (world, id) = World();
        var a = Player();
        var b = Player();
        world.AddHate(id, a, 10);

        world.AddHate(id, b, 10);
        TargetOf(world, id).Should().BeSameAs(a, "a tie keeps the current target");

        world.AddHate(id, b, 1);
        TargetOf(world, id).Should().BeSameAs(b);
    }

    [Test]
    public void A_provocation_takes_the_target_whatever_the_others_did()
    {
        var (world, id) = World();
        var a = Player(); var b = Player();
        world.ForceAggro(id, null);
        world.AddHate(id, a, 500);
        world.ForceAggro(id, b);
        TargetOf(world, id).Should().BeSameAs(b);
        world.GetHate(id, b).Should().Be(501);
        world.AddHate(id, a, 1);
        TargetOf(world, id).Should().BeSameAs(b, "a tie keeps the provoker");
        world.AddHate(id, a, 1);
        TargetOf(world, id).Should().BeSameAs(a, "the provoked monster is not bound for ever");

        world.AddHate(id, b, int.MaxValue);
        world.ForceAggro(id, a, 10);
        world.GetHate(id, a).Should().Be(int.MaxValue, "the hate does not wrap around");
    }

    [Test]
    public void The_hate_a_summon_drew_goes_down_with_its_own_share()
    {
        var (world, id) = World();
        var master = Player();
        world.AddHate(id, master, 100);
        world.AddSummonHate(id, master, 7, 400);
        world.TryGetSummonFocus(id, master, out var focus).Should().BeTrue();
        focus.Should().Be(7u);

        world.ReduceSummonHate(id, master, 8, 100);
        world.ReduceSummonHate(id, null, 7, 100);
        world.GetHate(id, master).Should().Be(500, "another summon drew none of it");
        world.ReduceSummonHate(id, master, 7, 50);
        world.GetHate(id, master).Should().Be(300);
        world.ReduceSummonHate(id, master, 7, 250);
        world.GetHate(id, master).Should().Be(100, "never more than the summon's own share");
        world.TryGetSummonFocus(id, master, out _).Should().BeFalse();
    }

    [Test]
    public void A_summon_that_leaves_takes_only_its_own_hate_away()
    {
        var (world, id) = World();
        var fighter = Player(); var master = Player();
        world.AddHate(id, fighter, 1000);
        world.AddSummonHate(id, master, 7, 400);

        world.ForgetSummon(master, 9).Should().BeEmpty();
        world.GetHate(id, master).Should().Be(400);
        world.ForgetSummon(master, 7).Should().BeEmpty("the monster was fighting somebody else");
        world.GetHate(id, master).Should().Be(0);
        TargetOf(world, id).Should().BeSameAs(fighter);

        world.ClearAggroFor(fighter);
        world.AddSummonHate(id, master, 7, 400);
        world.ForgetSummon(master, 7).Should().Equal(id);
        world.SnapshotAggro().Should().BeEmpty();
    }

    [Test]
    public void The_dead_hate_nobody()
    {
        var (world, id) = World();
        var a = Player();
        world.Kill(id, DateTime.UtcNow.AddHours(1));
        world.ForceAggro(id, a);
        world.AddSummonHate(id, a, 7, 10);
        world.SnapshotAggro().Should().BeEmpty();
        world.GetHate(id, a).Should().Be(0);
    }

    /// <summary>
    /// <c>AI_processAttack</c>: a player who leads the monster away is given up for half of its hate, and
    /// finds it in a frenzy when it comes back (state 4503, <c>addHate</c>).
    /// </summary>
    [Test]
    public void A_player_who_hits_and_runs_is_given_up_then_met_by_a_frenzy()
    {
        var (world, id) = World();
        var runner = Player();
        world.AddHate(id, runner, 1000);
        var now = ServerClock.Now;

        world.GivesUpOn(id, runner, 530, true, now).Should().BeFalse("it struck a moment ago");
        world.GivesUpOn(id, runner, 550, false, now).Should().BeTrue("out of sight and still widening");
        world.DropTarget(id).Should().BeFalse();
        world.TakeFrenzies().Should().BeEmpty();

        world.AddHate(id, runner, 10);
        world.GetHate(id, runner).Should().Be(510);
        world.TakeFrenzies().Should().Equal((id, 1));
        world.TakeFrenzies().Should().BeEmpty();

        world.GivesUpOn(id, runner, 530, true, now);
        world.GivesUpOn(id, runner, 550, true, now).Should().BeTrue();
        world.DropTarget(id);
        world.AddHate(id, runner, 10);
        world.TakeFrenzies().Should().Equal(new[] { (id, 2) }, "the second time is worse");
        MonsterWorldState.FrenzyTicks(1).Should().Be(300);
        MonsterWorldState.FrenzyTicks(2).Should().Be(500);
    }

    [Test]
    public void A_monster_gives_up_on_a_walker_who_has_not_struck_for_a_while()
    {
        var (world, id) = World();
        var runner = Player();
        world.AddHate(id, runner, 1000);
        var later = unchecked(ServerClock.Now + 2600);

        world.GivesUpOn(id, runner, 350, true, later).Should().BeFalse("within thirty metres");
        world.GivesUpOn(id, runner, 370, false, later).Should().BeFalse("it stands");
        world.GivesUpOn(id, Player(), 370, true, later).Should().BeFalse("not its target");
        world.GivesUpOn(id, runner, 370, true, later).Should().BeTrue();
    }

    [Test]
    public void A_distance_that_shrinks_gives_nobody_up()
    {
        var (world, id) = World();
        var runner = Player();
        world.AddHate(id, runner, 1000);
        var now = ServerClock.Now;
        world.GivesUpOn(id, runner, 800, true, now).Should().BeFalse("the first look only remembers the distance");
        world.GivesUpOn(id, runner, 700, true, now).Should().BeFalse();
    }

    [Test]
    public void A_little_hate_is_forgotten_for_good()
    {
        var (world, id) = World();
        var runner = Player();
        world.AddHate(id, runner, 100);
        var now = ServerClock.Now;
        world.GivesUpOn(id, runner, 530, true, now);
        world.GivesUpOn(id, runner, 550, true, now).Should().BeTrue();
        world.DropTarget(id);

        world.AddHate(id, runner, 10);

        world.GetHate(id, runner).Should().Be(10);
        world.TakeFrenzies().Should().BeEmpty();
    }

    [Test]
    public void Hate_never_goes_below_zero()
    {
        var (world, id) = World();
        var a = Player();

        world.AddHate(id, a, 5);
        world.AddHate(id, a, -50);

        world.GetHate(id, a).Should().Be(0);
    }

    [Test]
    public void A_lost_target_hands_over_to_the_next_most_hated_enemy()
    {
        var (world, id) = World();
        var a = Player();
        var b = Player();
        var c = Player();
        world.AddHate(id, a, 30);
        world.AddHate(id, b, 10);
        world.AddHate(id, c, 20);

        world.DropTarget(id).Should().BeTrue();
        TargetOf(world, id).Should().BeSameAs(c);

        world.DropTarget(id).Should().BeTrue();
        world.DropTarget(id).Should().BeFalse("nobody is left");
        world.SnapshotAggro().Should().BeEmpty();
    }

    [Test]
    public void A_leaving_player_is_struck_off_every_list_and_a_death_clears_it()
    {
        var (world, id) = World();
        var a = Player();
        var b = Player();
        world.AddHate(id, a, 30);
        world.AddHate(id, b, 10);

        world.ClearAggroFor(b);
        world.GetHate(id, b).Should().Be(0);
        TargetOf(world, id).Should().BeSameAs(a);

        world.Kill(id, DateTime.UtcNow.AddMinutes(1));
        world.GetHate(id, a).Should().Be(0);
        world.AddHate(id, a, 10);
        world.SnapshotAggro().Should().BeEmpty("a corpse hates nobody");
    }

    [Test]
    public void A_heal_draws_the_hate_of_the_healed_players_enemies()
    {
        var (world, id) = World();
        var tank = Player();
        var healer = Player();
        world.AddHate(id, tank, 10);

        world.AddHateFromHelp(tank, healer, 25);

        world.GetHate(id, healer).Should().Be(25);
        TargetOf(world, id).Should().BeSameAs(healer);
    }

    [TestCase(0, 100, 10, 2, 0)]
    [TestCase(-1, 100, 10, 2, 120)]
    [TestCase(2, 30, 5, 2, 230)]
    public void A_skill_is_worth_its_hate_points(double hateMod, int basic, double perLevel, int level, int expected)
    {
        HateRules.SkillHate((decimal)hateMod, basic, (decimal)perLevel, level, 100).Should().Be(expected);
    }
}
