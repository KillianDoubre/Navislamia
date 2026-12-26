using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;

namespace Tests.Game;

/// <summary>The formulas and the choices behind the skills that do more than strike, with the variables they read.</summary>
[TestFixture]
public class SkillEffectRulesTests
{
    private sealed class Dice : ICombatRandom
    {
        public int Roll { get; init; }
        public int Next(int maxExclusive) => Math.Min(Roll, maxExclusive - 1);
    }

    private static CastableBuffFields Fields(int effect, params (int Index, float Value)[] vars)
    {
        var values = new decimal[20];
        foreach (var (index, value) in vars) values[index] = (decimal)value;
        return new CastableBuffFields(1, SkillCastKind.Buff, 0, 0, values, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, EffectType: effect);
    }

    // ------------------------------------------------------------------------------------------------ taking and giving

    [Test]
    public void Absorptions_are_shares_of_the_damage()
    {
        SkillEffectRules.Absorbed(Fields(30002, (4, 0.1f), (5, 0.05f)), 3, 1000).Should().Be(new SkillPools(100, 50));
        SkillEffectRules.Absorbed(Fields(235, (6, 0.25f), (7, 0.05f), (9, 0f), (10, 0.05f)), 5, 1000)
            .Should().Be(new SkillPools(500, 250), "235 grows with the level");
        SkillEffectRules.Absorbed(Fields(30001, (4, 1f)), 1, 1000).Should().Be(default(SkillPools));
    }

    [TestCase(237, 50f, 10f, 80)]
    [TestCase(238, 0.1f, 0.05f, 125)]
    [TestCase(238, -1f, 0f, 0)]
    [TestCase(30001, 50f, 10f, 0)]
    public void Burnt_mana_is_flat_or_a_share_of_the_maximum(int effect, float fixedPart, float perLevel, int expected) =>
        SkillEffectRules.ManaBurnt(Fields(effect, (0, fixedPart), (1, perLevel)), 3, 500).Should().Be(expected);

    [TestCase(400, 120, 240f)]
    [TestCase(0, 0, 0f)]
    public void The_blow_of_the_remaining_mana_never_takes_more_than_there_is(int mp, int cost, float damage)
    {
        var f = Fields(32251, (4, 1f), (5, 1f), (6, 0.2f), (7, 0.1f));

        SkillEffectRules.RemainingManaBlow(f, 1, mp).Should().Be((cost, damage));
        SkillEffectRules.RemainingManaBlow(f, 20, mp).Mp.Should().Be(mp, "a share above one is all of it");
    }

    [Test]
    public void The_first_state_carried_is_the_one_consumed()
    {
        var f = Fields(240, (0, 11), (1, 12), (3, 14), (4, 1));

        SkillEffectRules.ConsumedState(f, state => state is 12 or 14).Should().Be(12);
        SkillEffectRules.ConsumedState(f, _ => false).Should().Be(0);
        SkillEffectRules.RemovesConsumedState(f).Should().BeTrue();
        SkillEffectRules.RemovesConsumedState(Fields(240, (0, 11))).Should().BeFalse();
    }

    // ------------------------------------------------------------------------------------------------------- the heals

    [Test]
    public void A_heal_of_both_pools_reads_one_formula_for_each()
    {
        var vars = new[]
        {
            (0, 1f), (1, 0.5f), (2, 10f), (3, 0.01f), (4, 0f), (5, 0.1f), (6, 0f), (7, 5f), (8, 0.02f), (9, 0f), (10, 7f), (11, 3f),
            (12, 0.1f), (13, 0.2f)
        };

        SkillEffectRules.Heal(Fields(508, vars), 2, 100, 1000, 500).Should().Be((240f, 40f, 0f),
            "508 keeps var10 and above for its region");
        SkillEffectRules.Heal(Fields(506, vars), 2, 100, 1000, 500).Should().Be((240f, 40f, 0f));
        SkillEffectRules.Heal(Fields(505, vars), 2, 100, 1000, 500).Should().Be((247f, 43f, 0f));
        SkillEffectRules.Heal(Fields(507, vars), 2, 100, 1000, 500).Should().Be((347f, 143f, 0f));
    }

    [TestCase(502, 0f, 330f)]
    [TestCase(522, 0f, 330f)]
    [TestCase(521, 430f, 0f)]
    public void A_heal_of_one_pool_takes_the_magic_a_flat_part_and_a_share(int effect, float hp, float mp)
    {
        var f = Fields(effect, (0, 1f), (1, 0.5f), (2, 10f), (3, 10f), (4, 0f), (5, 0.1f));

        SkillEffectRules.Heal(f, 2, 100, 1000, 500).Should().Be((hp, mp, 0f));
    }

    [Test]
    public void A_heal_up_to_a_share_gives_nothing_above_it()
    {
        var f = Fields(513, (0, 0.5f), (3, 0.4f));

        SkillEffectRules.Heal(f, 1, 0, 1000, 500, hp: 300, mp: 50).Should().Be((200f, 150f, 0f));
        SkillEffectRules.Heal(f, 1, 0, 1000, 500, hp: 800, mp: 400).Should().Be((0f, 0f, 0f));
    }

    [Test]
    public void Each_point_of_energy_gives_a_flat_part_and_a_share()
    {
        var f = Fields(32261, (0, 10f), (1, 5f), (2, 0f), (3, 0.01f), (4, 2f), (5, 1f), (6, 0.1f), (7, 0f));

        SkillEffectRules.PerEnergy(f, 2, 1000, 500).Should().Be((40f, 54f));
    }

    [Test]
    public void The_healing_ground_beats_until_it_ends()
    {
        var ground = SkillEffectRules.HealingGround(Fields(353, (6, 2f), (7, 5f), (8, 1f), (9, 3f), (10, 2f)), 5);

        ground.Should().Be((1000u, 200u, 36f, 2));
        SkillEffectRules.HealingGround(Fields(353), 1).Interval.Should().Be(1, "a beat never lasts nothing");
    }

    // ------------------------------------------------------------------------------------------------------ the states

    [Test]
    public void States_without_a_duration_last_a_minute()
    {
        SkillEffectRules.LastingTicks(Fields(605) with { StateSecond = -1 }, 1).Should().Be(6000);
        SkillEffectRules.LastingTicks(Fields(605) with { StateSecond = 5, StateSecondPerLevel = 1 }, 3).Should().Be(800);
        SkillEffectRules.LastingTicks(Fields(605), 1).Should().Be(0);
    }

    [Test]
    public void The_states_of_a_skill_are_its_own_then_those_of_its_family()
    {
        var vars = Enumerable.Range(0, 14).Select(i => (i, 100f + i)).ToArray();
        int[] States(int effect) => SkillEffectRules.TargetStates(Fields(effect, vars) with { StateId = 9 }).ToArray();

        States(30001).Should().Equal(9);
        States(301).Should().Equal(9, 100, 101, 102, 103, 104);
        States(268).Should().Equal(9, 106, 107, 108, 109, 110, 111);
        SkillEffectRules.CasterStates(Fields(311, vars)).Should().Equal(105, 106, 107, 108, 109);
        SkillEffectRules.CasterStates(Fields(301, vars)).Should().BeEmpty();
        SkillEffectRules.CleansingStates(Fields(310, vars) with { StateId = 9 }).Should().Equal(9, 112, 113);
    }

    [Test]
    public void The_states_of_a_transformation_stop_at_the_first_hole()
    {
        SkillEffectRules.Unsummoning(Fields(605, (0, 1), (1, 2), (3, 4))).States.Should().Equal(1, 2);
        SkillEffectRules.Unsummoning(Fields(605, (0, 1))).KeepsTheSummon.Should().BeFalse();
        SkillEffectRules.Unsummoning(Fields(605, (0, 1), (6, 1))).KeepsTheSummon.Should().BeTrue();
    }

    [Test]
    public void The_steps_of_a_curse_lead_to_the_blow()
    {
        // Three steps: 11, 12, 13, each with its chance.
        var f = Fields(310, (0, 11), (1, 50), (2, 5), (3, 12), (4, 40), (5, 5), (6, 13), (7, 30), (8, 5), (12, 1), (13, 0.5f), (15, 4), (16, 1));

        SkillEffectRules.Step(f, 2, _ => false).Should().Be((0, 11, 60, false));
        SkillEffectRules.Step(f, 2, s => s == 11).Should().Be((11, 12, 60, false), "the chance of the step held");
        SkillEffectRules.Step(f, 2, s => s is 11 or 12).Should().Be((12, 13, 50, false), "the highest step counts");
        SkillEffectRules.Step(f, 2, s => s == 13).Should().Be((13, 0, 100, true));
        SkillEffectRules.StepDamage(f, 2, 100).Should().Be(200);
        SkillEffectRules.StepDuration(f, 2).Should().Be(600);
        SkillEffectRules.Step(Fields(310), 2, _ => true).Should().Be(default((int, int, int, bool)));
    }

    [Test]
    public void A_dispel_names_its_states_or_takes_them_all()
    {
        var named = SkillEffectRules.GoodStatesRemoved(Fields(303, (0, 21), (1, 10), (3, 22), (7, 23), (9, 50), (10, 5)), 3);
        named.Chance.Should().Be(65);
        named.LevelCap.Should().Be(30);
        named.States.Should().Equal(21, 22, 23);

        SkillEffectRules.GoodStatesRemoved(Fields(303, (0, 21), (8, 1)), 3).States.Should().BeNull("every one of them");

        var groups = SkillEffectRules.GroupStatesRemoved(Fields(310, (0, 40), (1, 10), (2, 1), (3, 1), (4, 1), (5, 7), (9, 8)), 2);
        groups.Chance.Should().Be(60);
        groups.Count.Should().Be(3);
        groups.Order.Should().Be(1);
        groups.Groups.Should().BeEquivalentTo(new[] { 7, 8 });
    }

    // -------------------------------------------------------------------------------------------------- whom they touch

    [Test]
    public void Only_307_looks_at_the_creature_group()
    {
        SkillEffectRules.TouchesGroup(Fields(301), 5).Should().BeTrue();
        SkillEffectRules.TouchesGroup(Fields(307, (6, 4), (11, 5)), 5).Should().BeTrue();
        SkillEffectRules.TouchesGroup(Fields(307, (6, 4)), 5).Should().BeFalse();
    }

    [TestCase(9, false, 200, true)]
    [TestCase(8, false, 200, false, Description = "another group")]
    [TestCase(9, true, 200, false, Description = "a boss")]
    [TestCase(9, false, 99, false, Description = "under the lower bound")]
    [TestCase(9, false, 301, false, Description = "over the upper bound")]
    public void A_death_blow_chooses_its_target(int group, bool boss, int hp, bool touches) =>
        SkillEffectRules.DeathblowTouches(Fields(234, (8, 9), (9, 10), (10, 30)), 1, group, boss, hp, 1000, _ => false)
            .Should().Be(touches);

    [Test]
    public void A_death_blow_may_want_states_or_any_group()
    {
        var f = Fields(234, (6, 1.5f), (7, 0.5f), (8, SkillEffectRules.EveryCreatureGroup), (11, 31), (12, 32));

        SkillEffectRules.DeathblowTouches(f, 1, 3, false, 1000, 1000, s => s is 31 or 32).Should().BeTrue();
        SkillEffectRules.DeathblowTouches(f, 1, 3, false, 1000, 1000, s => s == 31).Should().BeFalse("it wants both");
        SkillEffectRules.DeathChance(f, 3).Should().Be(300);
    }

    // ------------------------------------------------------------------------------------------------------- the chains

    private sealed record Link(string Name, float Distance, int Hp, int MaxHp);

    private static readonly Link[] Crowd =
    {
        new("near", 10, 100, 100), new("wounded", 20, 500, 1000), new("dying", 30, 10, 300), new("away", 60, 1, 5000)
    };

    [TestCase(SkillChainOrder.Nearest, "near")]
    [TestCase(SkillChainOrder.MostHpLost, "wounded")]
    [TestCase(SkillChainOrder.MostHpShareLost, "dying")]
    [TestCase(SkillChainOrder.Random, "wounded")]
    public void A_chain_chooses_its_next_target(SkillChainOrder order, string expected) =>
        Next(new SkillChain(5, 0, 50, 100, false, order, 0), Crowd, new HashSet<string>())!.Name.Should().Be(expected);

    [Test]
    public void A_chain_that_comes_back_never_hits_the_same_one_twice_in_a_row()
    {
        var two = Crowd.Take(2).ToArray();
        var everybody = new HashSet<string> { "near", "wounded" };

        Next(new SkillChain(5, 0, 50, 100, false, SkillChainOrder.Nearest, 0), two, everybody).Should().BeNull();
        Next(new SkillChain(5, 0, 50, 100, true, SkillChainOrder.Nearest, 0), two, everybody, last: two[0])!.Name.Should().Be("wounded");
    }

    private static Link? Next(SkillChain chain, Link[] candidates, HashSet<string> hit, Link? last = null) =>
        SkillEffectRules.NextOfChain(chain, candidates, last ?? candidates[^1], hit, l => l.Name, l => l.Distance,
            l => (l.Hp, l.MaxHp), new Dice { Roll = 1 });

    [Test]
    public void A_chain_has_at_least_one_hit()
    {
        var chain = SkillEffectRules.Chain(Fields(32062, (4, 3), (5, 1), (6, -0.1f), (9, 4), (10, 1), (11, 2), (12, 1)) with { CastRange = 10 }, 2);

        chain.Should().Be(new SkillChain(5, -0.1f, 48, 240, true, SkillChainOrder.MostHpLost, 1));
        SkillEffectRules.Chain(Fields(32062), 1).Count.Should().Be(1);
    }

    // ---------------------------------------------------------------------------------------------- traps and rushes

    [Test]
    public void A_trap_strikes_once_or_for_a_while()
    {
        var vars = new[] { (0, 2f), (1, 100f), (2, 10f), (3, 30f), (4, 5f), (5, 4f), (6, 3f), (7, 5f), (8, 1f), (9, 2f) };

        SkillEffectRules.Trap(Fields(381, vars), 1).Should().Be(new SkillTrap(3500, 24, 48, 110, false, 1, 200, 0));
        SkillEffectRules.Trap(Fields(382, vars), 1).Magical.Should().BeTrue();
        SkillEffectRules.Trap(Fields(383, vars), 1).Should().Be(new SkillTrap(3500, 24, 48, 110, false, 4, 200, 3));
        SkillEffectRules.Trap(Fields(384, vars), 1).Should().Be(new SkillTrap(3500, 24, 48, 110, true, 4, 200, 3));
    }

    [Test]
    public void A_rush_stops_against_its_target()
    {
        SkillEffectRules.RushEnd(0, 0, 30, 40, 10).Should().Be((24f, 32f, 40f));
        SkillEffectRules.RushEnd(0, 0, 6, 8, 10).Should().BeNull("they already touch");
        SkillEffectRules.RushEnd(0, 0, float.NaN, 8, 10).Should().BeNull();
    }

    [Test]
    public void A_rush_gains_damage_with_the_distance_unless_it_names_its_speed()
    {
        SkillEffectRules.Rush(Fields(151, (2, 5)), 140).Should().Be((140f, 50u, 55f), "eleven whole units of twelve");
        SkillEffectRules.Rush(Fields(30004, (2, 5), (5, 210)), 140).Should().Be((210f, 40u, 0f));
        SkillEffectRules.Rush(Fields(30004), 140).Speed.Should().Be(SkillEffectRules.DefaultRushSpeed);
        SkillEffectRules.RushMinimum(Fields(152, (3, 5))).Should().Be(60);
        SkillEffectRules.RushMinimum(Fields(30004, (4, 6))).Should().Be(72);
    }
}
