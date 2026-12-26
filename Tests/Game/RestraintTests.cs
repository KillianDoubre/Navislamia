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
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>What the states of a unit keep it from doing (<see cref="Restraint"/>), and which ones a monster refuses.</summary>
[TestFixture]
public class RestraintTests
{
    private const int Stun = 6006, Root = 13023, Mute = 6013, Fear = Restraint.FearState;

    private static IStateCatalog States()
    {
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.GetRule(A<int>._)).ReturnsLazily((int id) => Rule(id));
        return states;
    }

    private static StateRule Rule(int id, StateTimeType time = 0) =>
        new(id, Array.Empty<int>(), 0, time, 0, id == Fear ? new[] { 0m, 30m } : Array.Empty<decimal>());

    private static (MonsterWorldState World, long Id) World(int type = 0, int fightType = 0, bool aggressive = false)
    {
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll()).Returns(new[]
        {
            new MonsterResourceEntity { Id = 2101, Level = 1, Hp = 80, MonsterType = type, FightType = fightType, FirstAttack = aggressive ? 1 : 0 }
        });
        var world = new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
        {
            Spawns = { new MonsterSpawnPoint { MonsterId = 2101, X = 5000, Y = 5000, Count = 1, Radius = 0 } }
        }), stateCatalog: States());
        return (world, world.WithinRange(5000, 5000, 100).Single().InstanceId);
    }

    private static ActiveBuff State(int id, uint start, uint end) => new(1, id, 0, 1, start, end);

    [TestCase(Stun, ActionBlock.Everything)]
    [TestCase(Root, ActionBlock.Move)]
    [TestCase(Fear, ActionBlock.Everything)]
    [TestCase(1, ActionBlock.None)]
    public void A_state_holds_its_bearer_until_its_end(int state, ActionBlock expected)
    {
        var active = new[] { State(state, 100, 200) };

        Restraint.Of(States(), active, 150).Should().Be(expected);
        Restraint.Of(States(), active, 200).Should().Be(expected);
        Restraint.Of(States(), active, 201).Should().Be(ActionBlock.None, "the tick has not removed it yet, but it is over");
    }

    [Test]
    public void The_states_of_a_unit_add_up()
    {
        Restraint.Of(States(), new[] { State(Root, 0, 200), State(Mute, 0, uint.MaxValue) }, 100)
            .Should().Be(ActionBlock.Move | ActionBlock.Magic);
        Restraint.Of(null, new[] { State(Stun, 0, 200) }, 100).Should().Be(ActionBlock.None);
        Restraint.Of(States(), null, 100).Should().Be(ActionBlock.None);
    }

    [Test]
    public void A_fear_says_when_it_began_and_how_much_faster_its_bearer_runs()
    {
        Restraint.TryGetFear(States(), new[] { State(Stun, 1, 200), State(Fear, 50, 200) }, 100, out var fear, out var speed)
            .Should().BeTrue();
        fear.StartTick.Should().Be(50);
        speed.Should().Be(30f);

        Restraint.TryGetFear(States(), new[] { State(Fear, 50, 200) }, 300, out _, out _).Should().BeFalse();
        Restraint.TryGetFear(States(), null, 300, out _, out _).Should().BeFalse();
    }

    [Test]
    public void A_flight_leads_away_from_its_cause_then_anywhere()
    {
        Restraint.FlightEnd(100, 100, (100, 40), 0).Should().Be((100f, 220f));

        var (x, y) = Restraint.FlightEnd(100, 100, null, Math.PI / 2);
        x.Should().BeApproximately(220, 0.01f);
        y.Should().BeApproximately(100, 0.01f);
        Restraint.FlightEnd(100, 100, (100, 100), 0).Should().Be((100f, 220f), "nothing to run away from on the spot");
    }

    [Test]
    public void Mute_silences_every_skill_of_a_monster()
    {
        var (world, id) = World();
        world.BlockedActions(id).Should().Be(ActionBlock.None);

        world.AddState(id, Mute, 0, 1, 0, uint.MaxValue);

        world.BlockedActions(id).Should().Be(ActionBlock.Magic | ActionBlock.Skill);
        world.TryGetFear(id, out _, out _).Should().BeFalse();
        world.TryGetFear(9999, out _, out _).Should().BeFalse();
    }

    [Test]
    public void A_held_monster_does_not_stroll_and_a_stunned_one_attacks_nobody_on_sight()
    {
        var (world, id) = World(aggressive: true);
        var candidates = new List<(MonsterInstance Instance, float X, float Y)>();
        var later = DateTime.UtcNow.AddMinutes(5);
        world.TryBeginWander(id, DateTime.UtcNow, 10, out _).Should().BeFalse("the first call only plans the walk");
        world.AddState(id, Stun, 0, 1, 0, uint.MaxValue);

        world.TryBeginWander(id, later, 10, out _).Should().BeFalse();
        world.CollectAcquireCandidates(new[] { id }, candidates);
        candidates.Should().BeEmpty();

        world.ClearStates(id);
        world.TryBeginWander(id, later, 10, out _).Should().BeTrue();
        world.CollectAcquireCandidates(new[] { id }, candidates);
        candidates.Should().ContainSingle();
    }

    [Test]
    public void A_flight_stays_inside_the_map()
    {
        var (world, id) = World();

        world.BeginFlight(id, -50, 5000, 10).Should().BeNull();
        world.IsMoving(id).Should().BeFalse();
        world.BeginFlight(id, 5000, 5120, 10).Should().NotBeNull();
        world.IsMoving(id).Should().BeTrue();
    }

    [TestCase(11, 0, Stun, true, true)]
    [TestCase(11, 0, Stun, false, false)]
    [TestCase(10, 0, Stun, true, false)]
    [TestCase(0, MonsterFightType.Runaway, 1, false, true)]
    [TestCase(0, MonsterFightType.DungeonConnector, Fear, false, true)]
    [TestCase(0, MonsterFightType.AutoTrap, Fear, false, true)]
    [TestCase(0, MonsterFightType.AutoTrap, Stun, false, false)]
    [TestCase(0, 0, Fear, false, false)]
    public void A_boss_a_runaway_and_a_trap_refuse_what_the_rest_take(int type, int fightType, int state, bool notToBoss, bool refused)
    {
        var (world, id) = World(type, fightType);
        var rule = Rule(state, notToBoss ? StateTimeType.NotActableToBoss : 0);

        world.TryAddState(id, state, 0, 1, 0, uint.MaxValue, rule, _ => StateRule.None, out _, out var removed).Should().Be(!refused);

        removed.Should().BeEmpty();
        world.GetStates(id).Count.Should().Be(refused ? 0 : 1);
    }
}
