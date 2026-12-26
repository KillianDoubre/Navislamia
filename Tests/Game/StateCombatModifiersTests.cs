using System;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;
using M = Navislamia.Game.Services.Combat.StateCombatModifiers;

namespace Tests.Game;

/// <summary>Each state effect read as <c>StructCreature::applyState</c> reads it (<c>CalculateStat.cpp:1997-2895</c>).</summary>
[TestFixture]
public class StateCombatModifiersTests
{
    private static readonly Func<int, int> Lucky = _ => 0;
    private static readonly Func<int, int> Unlucky = n => n - 1;

    private static ActiveStateRule State(int id, int effect, int level, params (int Index, double Value)[] values) =>
        State(id, effect, level, StateTimeType.EraseOnDead, values);

    private static ActiveStateRule State(int id, int effect, int level, StateTimeType time, params (int Index, double Value)[] values)
    {
        var array = new decimal[20];
        foreach (var (index, value) in values) array[index] = Math.Round((decimal)value, 6);
        return new ActiveStateRule(new StateRule(id, Array.Empty<int>(), 0, time, effect, array), level);
    }

    private static ActiveStateRule[] One(int effect, int level, params (int, double)[] values) => new[] { State(1, effect, level, values) };

    // --------------------------------------------------------------------------------------- the damage one takes

    [TestCase(HitNature.Swing, false, 0.78f)] [TestCase(HitNature.PhysicalSkill, false, 0.56f)]
    [TestCase(HitNature.MagicalSkill, false, 0.90f)] [TestCase(HitNature.State, false, 0.34f)]
    public void Received_damage_grows_by_the_pair_of_the_hits_nature(HitNature nature, bool ranged, float expected) =>
        M.Penalty(One(M.AmpReceivedDamage, 2, (0, 99), (3, .3), (4, .02), (5, .5), (6, .03), (7, .7), (8, .04), (9, .8), (10, .05)),
            nature, ranged, 1, true, Lucky).StateRatio.Should().BeApproximately(expected, .0001f);

    [TestCase(1, false, true)] [TestCase(1, true, false)] [TestCase(2, true, true)] [TestCase(2, false, false)]
    public void Received_damage_may_only_answer_one_reach_of_swing(int reach, bool ranged, bool counts) =>
        M.Penalty(One(M.AmpReceivedDamage, 1, (0, reach), (7, .5)), HitNature.Swing, ranged, 1, true, Lucky)
            .StateRatio.Should().Be(counts ? .5f : 0f);

    [TestCase(M.ForceChip, HitNature.Swing, .4f)] [TestCase(M.ForceChip, HitNature.PhysicalSkill, .8f)]
    [TestCase(M.ForceChip, HitNature.MagicalSkill, 0f)] [TestCase(M.ForceChip, HitNature.State, 0f)]
    [TestCase(M.SoulChip, HitNature.MagicalSkill, .8f)] [TestCase(M.SoulChip, HitNature.PhysicalSkill, 0f)]
    [TestCase(M.LunarChip, HitNature.Swing, .4f)] [TestCase(M.LunarChip, HitNature.PhysicalSkill, .8f)]
    [TestCase(M.LunarChip, HitNature.MagicalSkill, .8f)] [TestCase(M.LunarChip, HitNature.State, 1.2f)]
    public void A_chip_counts_whole_on_a_monster_and_for_a_quarter_on_a_player(int chip, HitNature nature, float ratio)
    {
        var states = One(chip, 2, (0, .2), (1, .1), (2, .4), (3, .2), (12, .6), (13, .3));

        M.Penalty(states, nature, false, 1, false, Lucky).StateRatio.Should().BeApproximately(ratio, .0001f);
        M.Penalty(states, nature, false, 1, true, Lucky).StateRatio.Should().BeApproximately(ratio / 4, .0001f);
    }

    [TestCase(HitNature.Swing, .12f)] [TestCase(HitNature.PhysicalSkill, .34f)] [TestCase(HitNature.MagicalSkill, .56f)]
    [TestCase(HitNature.State, 0f)]
    public void A_percent_reduction_names_its_creature_groups_and_rolls(HitNature nature, float reduced)
    {
        var states = One(M.ReducePercentByGroup, 2, (0, .1), (1, .01), (2, .3), (3, .02), (4, .5), (5, .03), (6, 40), (7, 5), (11, 9));

        M.Penalty(states, nature, false, 9, true, _ => 39).StateRatio.Should().BeApproximately(-reduced, .0001f);
        M.Penalty(states, nature, false, 9, true, _ => 40).StateRatio.Should().Be(0f, "the chance is strict");
        M.Penalty(states, nature, false, 6, true, Lucky).StateRatio.Should().Be(0f, "another creature group");
    }

    [Test]
    public void A_flat_reduction_answers_any_group_through_99()
    {
        var states = One(M.ReduceValueByGroup, 2, (0, 10), (1, 5), (6, 100), (8, 99));

        M.Penalty(states, HitNature.Swing, false, 1234, true, Unlucky).StateFlat.Should().Be(-20);
    }

    [Test]
    public void The_two_part_states_read_their_own_columns()
    {
        var added = One(M.AddAndReduceDamage, 2, (9, 7), (10, 1), (15, 90), (16, 5), (17, 99));
        M.Penalty(added, HitNature.Swing, false, 1, true, _ => 99).StateFlat.Should().Be(-9);

        var both = One(M.ReducePercentAndValue, 1, (0, .2), (6, 100), (7, 99), (10, 30), (16, 100), (17, 99));
        var hit = M.Penalty(both, HitNature.Swing, false, 1, true, Unlucky);
        hit.StateRatio.Should().BeApproximately(-.2f, .0001f);
        hit.StateFlat.Should().Be(-30);
    }

    // ------------------------------------------------------------------------------------------- the swing's own

    [TestCase(99, false, true)] [TestCase(99, true, true)] [TestCase(0, false, true)] [TestCase(0, true, false)]
    [TestCase(1, true, true)] [TestCase(1, false, false)]
    public void A_swing_state_answers_melee_ranged_or_both(int kind, bool ranged, bool counts)
    {
        var states = One(M.OnNormalAttack, 2, (0, .1), (1, .05), (3, .5), (4, 3), (5, .4), (6, .1), (9, kind));

        var hit = M.SwingAdvantage(states, ranged, 20f);
        hit.AdvantageRatio.Should().BeApproximately(counts ? .2f : 0f, .0001f);
        hit.CriticalBonus.Should().Be(counts ? 20 + 6 : 0);
        M.SwingHate(states, ranged).Should().BeApproximately(!counts ? 1f : ranged ? 1.6f : 1.2f, .0001f);
    }

    // -------------------------------------------------------------------------------------------------- the skills

    private static ActiveStateRule Boost(params (int, double)[] more) => State(7, M.OnSkill, 2,
        new[] { (0, .1), (1, .05), (2, .3), (3, .1), (5, 99d), (6, -.01), (7, -.1), (8, 1d), (9, 99d), (10, 99d) }.Concat(more).ToArray());

    [Test]
    public void A_skill_state_moves_the_attack_magic_hate_cooldown_and_casting_of_the_skills_it_names()
    {
        var boost = M.OnCast(new[] { Boost((11, 5), (12, -1)) }, true, 3, true);

        boost.Attack.Should().BeApproximately(1.2f, .0001f);
        boost.Magic.Should().BeApproximately(1.5f, .0001f);
        boost.Hate.Should().BeApproximately(.98f, .0001f);
        boost.Cooldown.Should().BeApproximately(.8f, .0001f);
        boost.ManaCost.Should().Be(1f);
        boost.CastingOf(500).Should().Be(0f);
        boost.CastingOf(501).Should().Be(1f, "the state only shortens a cast of five seconds at most");
    }

    [TestCase(5, 3, false)] [TestCase(5, 2, true)] [TestCase(9, 1, false)] [TestCase(9, 2, true)]
    [TestCase(10, 0, false)] [TestCase(10, 1, true)]
    public void A_skill_state_names_an_element_a_nature_and_an_intent(int column, double wanted, bool counts)
    {
        // A harmful spell of element 2.
        M.OnCast(new[] { Boost((column, wanted)) }, true, 2, true).Should().Match<SkillBoost>(b => b != SkillBoost.None == counts);
        M.Exhausted(new[] { Boost((column, wanted)) }, true, 2, true, 100).Should().HaveCount(counts ? 1 : 0);
    }

    [TestCase(5, 2, true)] [TestCase(5, 1, false)] [TestCase(10, 2, true)] [TestCase(10, 1, false)]
    [TestCase(11, 1, true)] [TestCase(11, 0, false)]
    public void The_cost_state_reads_its_nature_and_intent_one_column_further(int column, double wanted, bool counts)
    {
        var values = new[] { (0, -.2), (5, 99d), (10, 99d), (11, 99d), (column, wanted) };
        M.OnCast(One(M.ManaCostIncrease, 1, values), true, 2, true).ManaCost.Should().BeApproximately(counts ? .8f : 1f, .0001f);
    }

    [TestCase(1, 0, 900u, true)] [TestCase(0, 0, 0u, false)] [TestCase(1, 5, 500u, true)] [TestCase(1, 5, 501u, false)]
    public void Only_a_state_that_served_is_used_up(double exhaustive, double within, uint delay, bool used) =>
        M.Exhausted(new[] { Boost((8, exhaustive), (11, within)) }, false, 1, false, delay).Should().Equal(used ? new[] { 7 } : Array.Empty<int>());

    [Test]
    public void The_additional_damage_of_a_skill_asks_for_its_nature_and_its_element()
    {
        var flat = One(M.AdditionalOnSkill, 2, (0, 10), (1, 5), (5, 2), (6, 50), (7, 10), (8, 3), (11, 1));
        M.OnSkillHit(flat, true, 2, null, 0, 0).Should().Equal(new AdditionalDamage(70, 3, 20, 0f));
        M.OnSkillHit(flat, false, 2, null, 0, 0).Should().BeEmpty("it names the spells");
        M.OnSkillHit(flat, true, 1, null, 0, 0).Should().BeEmpty("another element");

        var share = One(M.AmpAdditionalOnSkill, 1, (0, .25), (5, 99), (6, 100), (11, 99));
        M.OnSkillHit(share, false, 6, null, 0, 0).Should().Equal(new AdditionalDamage(100, 0, 0f, .25f));
    }

    [TestCase(0, 100)] [TestCase(1, 40)] [TestCase(99, 140)] [TestCase(2, 0)]
    public void The_damage_drawn_from_the_attack_names_the_attacks_it_reads(double source, int expected)
    {
        var state = State(1, M.DamageFromAttackPoint, 1, (0, .2), (1, 0), (4, source), (5, 60), (7, 4), (12, 1), (14, 99));

        var extra = M.FromAttackPoint(state, null, 500, 200);
        (extra?.Flat ?? 0f).Should().Be(expected);
        M.OnSkillHit(new[] { state }, false, 0, null, 500, 200).Should().HaveCount(expected > 0 ? 1 : 0);
        M.OnSkillHit(new[] { state }, true, 0, null, 500, 200).Should().BeEmpty("value_13 is the spells'");
    }

    [Test]
    public void The_damage_drawn_from_the_attack_asks_for_its_weapon()
    {
        var state = State(1, M.DamageFromAttackPoint, 1, (0, 1), (14, (int)ItemType.HeavyBow), (15, (int)ItemType.LightBow));
        M.FromAttackPoint(state, ItemType.LightBow, 10, 0)!.Value.Flat.Should().Be(10);
        M.FromAttackPoint(state, ItemType.OnehandSword, 10, 0).Should().BeNull();
        M.FromAttackPoint(state, null, 10, 0).Should().BeNull();
    }

    // ------------------------------------------------------------------------------------- what a hit brings back

    [Test]
    public void Each_drain_gives_what_its_kind_says()
    {
        (int, double)[] values = { (0, 10), (1, 1), (2, 4), (3, 1), (6, 30), (7, 10), (8, 99) };
        M.OnSwingHit(One(M.AddHpOnAttack, 2, values), null, _ => 49).Should().Be(new HitRecovery(Hp: 12, Mp: 6));
        M.OnSwingHit(One(M.Absorb, 2, values), null, _ => 49).Should().Be(new HitRecovery(HpRatio: 12, MpRatio: 6));
        M.OnSwingHit(One(M.Steal, 2, values), null, _ => 49).Should().Be(new HitRecovery(HpSteal: 12, MpSteal: 6));
        M.OnSwingHit(One(M.StealWithRegenStop, 2, values), null, _ => 49).Should().Be(new HitRecovery(HpSteal: 12, MpSteal: 6));
        M.OnSwingHit(One(M.Steal, 2, values), null, _ => 50).Should().Be(default(HitRecovery), "the roll is strict");
        M.OnSwingHit(One(21, 2, values), null, Lucky).Should().Be(default(HitRecovery));
    }

    [Test]
    public void A_drain_bound_to_a_weapon_needs_it_in_hand()
    {
        var state = One(M.Absorb, 1, (0, .1), (6, 100), (8, (int)ItemType.Dagger));
        M.OnSwingHit(state, ItemType.Dagger, Lucky).HpRatio.Should().BeApproximately(.1f, .0001f);
        M.OnSwingHit(state, ItemType.OnehandSword, Lucky).Should().Be(default(HitRecovery));
        M.OnSwingHit(state, null, Lucky).Should().Be(default(HitRecovery));
    }

    [Test]
    public void A_critical_hit_gives_its_author_hp_and_mp_by_chance()
    {
        var state = One(M.AddHpMpOnCritical, 2, (0, 20), (1, 5), (2, 8), (3, 1), (4, 50), (5, 5)).Append(State(1, 21, 1)).ToArray();
        M.OnCritical(state, _ => 59).Should().Be(new HitRecovery(Hp: 30, Mp: 10));
        M.OnCritical(state, _ => 60).Should().Be(default(HitRecovery));
    }

    [Test]
    public void The_healed_unit_makes_its_heals_better_not_the_healer()
    {
        var states = new[]
        {
            State(1, M.HealingAmplify, 2, (0, .1), (1, .05), (2, .2), (3, 0), (4, 10), (5, 1), (6, 6), (7, 2)),
            State(2, M.HealingChip, 5, (2, .1), (3, .02)), State(3, 1, 9, (0, 5))
        };

        var heal = M.Healed(states, HealRatios.None);
        heal.HpRatio.Should().BeApproximately(1.4f, .0001f);
        heal.MpRatio.Should().BeApproximately(1.2f, .0001f);
        (heal.Hp, heal.Mp).Should().Be((12, 10));
    }

    // --------------------------------------------------------------------------------------------------- the hate

    [TestCase(HateAct.Swing, true, ItemType.Dagger, 330)] [TestCase(HateAct.MagicalSkill, true, ItemType.Dagger, 100)]
    [TestCase(HateAct.Swing, false, ItemType.Dagger, 100)] [TestCase(HateAct.Swing, true, ItemType.OnehandSword, 100)]
    public void Hate_is_increased_then_multiplied_for_the_acts_and_weapons_named(HateAct act, bool harmful, ItemType weapon, int expected)
    {
        (int, double)[] named = { (8, (int)ItemType.Dagger), (10, (int)HateAct.Swing), (11, 1) };
        var states = new[]
        {
            State(1, M.IncreaseHate, 2, named.Append((0, 100)).Append((1, 10)).ToArray()),
            State(2, M.AmplifyHate, 5, named.Append((1, .1)).ToArray())
        };

        M.Hate(states, 100, act, harmful, weapon).Should().Be(expected);
        M.Hate(states, 100, act, harmful, null).Should().Be(100, "a bare hand names no weapon");
    }

    // ------------------------------------------------------------------------------------------ skills and HP held

    [Test]
    public void An_interruption_names_skills_up_to_the_first_blank()
    {
        var state = One(M.SkillInterruption, 1, (0, 4001), (1, 4002), (3, 4003));
        M.IsInterrupted(state, 4002).Should().BeTrue();
        M.IsInterrupted(state, 4003).Should().BeFalse("it stands after a blank");
        M.IsInterrupted(One(1, 1, (0, 4001)), 4001).Should().BeFalse();
    }

    [Test]
    public void A_state_adds_levels_to_the_skills_it_names()
    {
        var states = One(M.LendSkill, 2, (0, 100), (1, 1), (2, 2), (12, 300), (13, 4)).Concat(One(1, 1, (0, 100), (1, 9))).ToArray();
        M.AddedSkillLevel(states, 100).Should().Be(5);
        M.AddedSkillLevel(states, 300).Should().Be(4);
        M.AddedSkillLevel(states, 200).Should().Be(0);
    }

    [TestCase(1, 0, 1)] [TestCase(0, .3, 300)] [TestCase(500, .3, 500)] [TestCase(0, 0, 0)]
    public void The_hp_nothing_goes_under_is_the_larger_of_a_flat_and_a_share(double flat, double share, int expected) =>
        M.MinimumHp(One(M.Immortalize, 1, (0, flat), (1, share)).Concat(One(1, 1, (0, 900))).ToArray(), 1000).Should().Be(expected);

    [Test]
    public void A_changed_group_replaces_the_bearers()
    {
        M.ChangedGroup(One(M.ChangingGroup, 1, (0, 9)).Concat(One(1, 1, (0, 3))).ToArray()).Should().Be(9);
        M.ChangedGroup(Array.Empty<ActiveStateRule>()).Should().Be(0);
    }

    [Test]
    public void Resistances_add_up_state_by_state()
    {
        var states = new[]
        {
            State(1, M.ResistHarmfulState, 2, (0, 6006), (1, .1), (2, .05), (15, 6007), (16, 1)),
            State(M.LightningCongestion, 0, 3, (4, 10), (5, 5))
        };
        M.ResistChance(states, 6006).Should().BeApproximately(45f, .001f);
        M.ResistChance(states, 6007).Should().BeApproximately(125f, .001f);
        M.ResistChance(states, 6005).Should().BeApproximately(25f, .001f, "the congestion resists everything");
        M.ResistChance(states[..1], 6005).Should().Be(0f);
    }

    [TestCase(1000, 30)] [TestCase(20, 20)] [TestCase(-5, 0)]
    public void The_summon_takes_its_share_and_never_more_than_it_has(int hp, int expected) =>
        M.PassedDamage(new[] { State(5, 0, 9), State(M.PassDamageState, 0, 3, (1, .1)) }, 100, hp).Should().Be(expected);

    [Test]
    public void No_state_passes_no_damage() => M.PassedDamage(Array.Empty<ActiveStateRule>(), 100, 100).Should().Be(0);

    [Test]
    public void A_periodic_boost_multiplies_its_parts_by_the_parameters_named()
    {
        // Bit 0 is the strength, bit 4 the intelligence.
        var states = One(M.DotFromParameter, 2, (0, 3), (1, 1), (2, .5), (3, .01), (12, 1), (6, 99), (7, 2), (10, .02), (14, 16));
        var stats = new StatBlock { Strength = 10, Intelligence = 5 };

        var fire = M.OnPeriodicDamage(states, 3, stats);
        fire.Flat.Should().BeApproximately(2 * 10 + 2 * 5, .001f);
        fire.Ratio.Should().BeApproximately(.01f * 10 + .04f * 5, .001f);
        M.OnPeriodicDamage(states, 2, stats).Flat.Should().BeApproximately(10f, .001f, "only the part of any element");
        M.OnPeriodicDamage(states, 3, null).Should().Be((0f, 0f));
    }

    // --------------------------------------------------------------------------------------- hiding, waking, control

    [Test]
    public void A_hidden_unit_is_seen_within_the_range_detected()
    {
        var hidden = new[] { State(Stealth.Hide, 0, 1) };
        Stealth.IsHidden(hidden).Should().BeTrue();
        Stealth.IsHidden(new[] { State(Stealth.TraceOfFugitive, 0, 1) }).Should().BeTrue();
        Stealth.IsHidden(One(1, 1)).Should().BeFalse();

        Stealth.DetectRange(One(M.DetectInvisible, 3, (0, 6), (1, 1)).Append(State(2, 1, 1, (0, 50))).ToArray()).Should().Be(108f);
        Stealth.IsSeen(false, 0, 9999).Should().BeTrue();
        Stealth.IsSeen(true, 0, 0).Should().BeFalse("without detection, not even beside it");
        Stealth.IsSeen(true, 108, 108).Should().BeTrue();
        Stealth.IsSeen(true, 108, 109).Should().BeFalse();
    }

    [TestCase(StateWaking.Sleep, true)] [TestCase(StateWaking.Nightmare, true)] [TestCase(Stealth.Hide, true)]
    [TestCase(Stealth.TraceOfFugitive, true)] [TestCase(6006, false)]
    public void A_hit_wakes_the_states_that_say_so(int state, bool breaks) =>
        StateWaking.Breaks(State(state, 0, 1), Unlucky).Should().Be(breaks);

    [Test]
    public void A_hit_erases_the_flagged_states_and_breaks_the_ice_by_chance()
    {
        StateWaking.Breaks(State(1, 1, 1, StateTimeType.EraseOnDamaged), Unlucky).Should().BeTrue();
        foreach (var ice in new[] { StateWaking.Frozen, StateWaking.TotalFrozen })
        {
            var state = State(ice, 0, 2, (4, .1), (5, .05));
            StateWaking.Breaks(state, _ => 19).Should().BeTrue();
            StateWaking.Breaks(state, _ => 20).Should().BeFalse();
        }
    }

    [TestCase(6012, 0, "", true)] [TestCase(201085, 0, "", true)] [TestCase(6006, 0, "", false)]
    [TestCase(1, 82, "0,0,0,0,0,1", true)] [TestCase(1, 82, "1,1,1,1,1,0", false)] [TestCase(1, 104, "0,0,0,0,1", true)]
    [TestCase(1, 104, "", false)] [TestCase(1, 1, "1,1,1,1,1,1", false)]
    public void Some_states_put_their_bearer_out_of_reach(int state, int effect, string values, bool expected) =>
        AttackMechanics.Untouchable(state, effect,
            values.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(decimal.Parse).ToArray()).Should().Be(expected);

    [Test]
    public void A_state_without_values_puts_nobody_out_of_reach() => AttackMechanics.Untouchable(1, 82, null).Should().BeFalse();
}
