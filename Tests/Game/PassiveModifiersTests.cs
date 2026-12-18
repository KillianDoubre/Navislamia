using System;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The rules of the passives that are no stat, on the Epic 7 <c>SkillResource</c> rows.</summary>
[TestFixture]
public class PassiveModifiersTests
{
    private static ActivePassive Rule(int id, int effect, int level, params double[] values) =>
        new(id, effect, values.Select(v => (decimal)v).Concat(Enumerable.Repeat(0m, 20)).Take(20).ToArray(), level);

    private static readonly Func<int, int> Never = _ => 99;
    private static readonly Func<int, int> Always = _ => 0;

    [Test]
    public void Damage_rises_against_a_target_under_one_of_the_states()
    {
        // 21310: magic damage +15 % per level against 314025, 163002 or 13003.
        var rules = new[] { Rule(21310, 32032, 2, 314025, 163002, 13003, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.15) };
        HitModifiers On(HitNature nature, params int[] states) =>
            PassiveModifiers.OnHit(rules, nature, new HitTarget(states, 100f, 0), Never);

        On(HitNature.MagicalSkill, 5, 163002).Ratio.Should().BeApproximately(0.3f, 0.0001f);
        On(HitNature.PhysicalSkill, 163002).Ratio.Should().Be(0f);
        On(HitNature.MagicalSkill, 5).Should().Be(HitModifiers.None);
        On(HitNature.MagicalSkill).Should().Be(HitModifiers.None);
    }

    [Test]
    public void An_and_condition_asks_for_every_state()
    {
        var rules = new[] { Rule(1, 32031, 1, 10, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 40) };
        HitModifiers On(params int[] states) => PassiveModifiers.OnHit(rules, HitNature.Swing, new HitTarget(states, 100f, 0), Never);

        On(10, 11).Flat.Should().Be(40);
        On(10).Flat.Should().Be(0);
    }

    [Test]
    public void Damage_and_critical_rise_against_a_weakened_target()
    {
        // 31409: every damage +2 % per level under 30 %; 41201: critical +50 per level under 20 %.
        var rules = new[]
        {
            Rule(31409, 32202, 5, 30, 0, 0, 0.02, 0, 0.02, 0, 0.02, 0, 0, 100, 99, 0, 0, 0, 0, 0, 0, 99),
            Rule(41201, 32202, 1, 20, 0, 0, 0, 0, 0, 0, 0, 0, 50, 100, 99)
        };
        HitModifiers At(float hp) => PassiveModifiers.OnHit(rules, HitNature.Swing, new HitTarget(null, hp, 3), _ => 99);

        At(31f).Should().Be(HitModifiers.None);
        At(30f).Ratio.Should().BeApproximately(0.1f, 0.0001f);
        At(30f).CriticalBonus.Should().Be(0);
        At(20f).CriticalBonus.Should().Be(50);
    }

    [Test]
    public void A_creature_type_bounds_the_bonus_against_the_weakened()
    {
        var rules = new[] { Rule(1, 32202, 1, 50, 0, 0.5, 0, 0, 0, 0, 0, 0, 0, 100, 4, 6) };
        float On(int group) => PassiveModifiers.OnHit(rules, HitNature.Swing, new HitTarget(null, 10f, group), Always).Ratio;

        On(6).Should().Be(0.5f);
        On(5).Should().Be(0f);
    }

    [Test]
    public void Skill_cost_is_flat_then_proportional()
    {
        // 41319: every skill's MP cost -15 % per level.
        var every = PassiveModifiers.CostOf(new[] { Rule(41319, 32171, 2, 0, 0, 0, 0, 0, 0, 0, 0, -0.15, 1) }, 777);
        every.Mp(100f).Should().Be(70);
        every.Hp(100f).Should().Be(100);

        var one = new[] { Rule(1, 32171, 1, 0, 0, -10, 0, 0, 0, 0, 0, 0, 0, 777) };
        PassiveModifiers.CostOf(one, 777).Mp(100f).Should().Be(90);
        PassiveModifiers.CostOf(one, 778).Mp(100f).Should().Be(100);
        PassiveModifiers.CostOf(one, 777).Mp(5f).Should().Be(0);
        PassiveModifiers.CostOf(null, 777).Mp(5f).Should().Be(5);
    }

    [Test]
    public void State_resistance_names_its_states()
    {
        var rules = new[] { Rule(31219, 32183, 2, 6005, 0, 0.2, 6006, 0, 0.2, 6014, 0, 0.2) };

        PassiveModifiers.ResistChance(rules, 6006).Should().BeApproximately(40f, 0.001f);
        PassiveModifiers.ResistChance(rules, 6007).Should().Be(0f);
        PassiveModifiers.ResistChance(rules, 0).Should().Be(0f);
    }

    [Test]
    public void Summon_experience_amplifies_the_one_out_and_opens_the_others()
    {
        // 1821: +5 % per level out, 1 % per level in.
        var (active, inactive) = PassiveModifiers.SummonExpRatios(new[] { Rule(1821, 32001, 10, 0, 0.05, 0, 0.01) });
        active.Should().BeApproximately(1.5f, 0.0001f);
        inactive.Should().BeApproximately(0.1f, 0.0001f);
        PassiveModifiers.SummonExpRatios(null).Should().Be((1f, 0f));
    }

    [Test]
    public void Heals_are_amplified_for_spells_and_for_items_only_on_request()
    {
        // 21128 HP +3 % per level on spells, 41301 MP +20 % per level on items too.
        var heals = PassiveModifiers.Heals(new[]
        {
            Rule(21128, 32271, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.03),
            Rule(41301, 32271, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.2, 1)
        });

        heals.Hp.Should().BeApproximately(1.15f, 0.0001f);
        heals.HpByItem.Should().Be(1f);
        heals.Mp.Should().BeApproximately(1.4f, 0.0001f);
        heals.MpByItem.Should().BeApproximately(1.4f, 0.0001f);
    }

    [Test]
    public void Absorption_follows_its_attack_types_its_weapon_and_its_chance()
    {
        // 31309: 0.3 % of a harmful magic hit in HP, 10 % chance per level.
        var rules = new[] { Rule(31309, 32211, 5, 0.003, 0, 0, 0, 20, 0, 0, 10, 99) };

        PassiveModifiers.Absorbs(rules, 0, EnergyProcs.MagicalSkill | EnergyProcs.Harmful, _ => 49).HpRatio.Should().BeApproximately(0.003f, 0.00001f);
        PassiveModifiers.Absorbs(rules, 0, EnergyProcs.MagicalSkill | EnergyProcs.Harmful, _ => 50).HpRatio.Should().Be(0f);
        PassiveModifiers.Absorbs(rules, 0, EnergyProcs.NormalAttack, Always).HpRatio.Should().Be(0f);

        var sword = new[] { Rule(1, 32212, 1, 30, 0, 12, 0, 1, 0, 100, 0, 101) };
        PassiveModifiers.Absorbs(sword, 101, EnergyProcs.NormalAttack, Always).Should().Be(new HitAbsorb(0f, 0f, 30, 12));
        PassiveModifiers.Absorbs(sword, 102, EnergyProcs.NormalAttack, Always).Should().Be(default(HitAbsorb));
    }

    // --- in the damage rule ---

    private sealed class Dice : ICombatRandom
    {
        private readonly int _percent;
        public Dice(int percent) => _percent = percent;
        public int Next(int maxExclusive) => maxExclusive == 10001 ? 5000 : _percent;
    }

    private static HitResult Hit(StatBlock attacker, StatBlock target, HitModifiers modifiers = default,
        DamageKind kind = DamageKind.Physical, int dice = 99) =>
        CombatFormulas.Resolve(Combatant.From(attacker, 10), Combatant.From(target, 10), 1000f, kind, 0, 0,
            new Dice(dice), 0, modifiers);

    private static StatBlock Attacker(Action<StatBlock> change = null)
    {
        var stats = new StatBlock { CriticalPower = 100 };
        change?.Invoke(stats);
        return stats;
    }

    [Test]
    public void Defence_is_ignored_flat_then_by_percent()
    {
        var target = new StatBlock { Defence = 1000f };
        var bare = CombatFormulas.DefendedDamage(10, 1000f, 1000f);
        Hit(Attacker(), target).Damage.Should().Be(bare);

        Hit(Attacker(s => { s.Add(StatTarget.PhysicalDefIgnore, 200f); s.Add(StatTarget.PhysicalDefIgnoreRatio, 50f); }), target)
            .Damage.Should().Be(CombatFormulas.DefendedDamage(10, 1000f, 400f));
        Hit(Attacker(s => s.Add(StatTarget.PhysicalDefIgnore, 5000f)), target)
            .Damage.Should().Be(CombatFormulas.DefendedDamage(10, 1000f, 0f));
    }

    [Test]
    public void Penetration_gives_back_a_share_of_what_the_defence_took()
    {
        var target = new StatBlock { Defence = 1000f, MagicDefence = 1000f };
        var defended = CombatFormulas.DefendedDamage(10, 1000f, 1000f);
        var naked = CombatFormulas.DefendedDamage(10, 1000f, 0f);

        Hit(Attacker(s => s.Add(StatTarget.PhysicalPenetrationRatio, 50f)), target)
            .Damage.Should().Be(defended + (int)((naked - defended) * 0.5f));
        Hit(Attacker(s => s.Add(StatTarget.PhysicalPenetration, 100000f)), target).Damage.Should().Be(naked);
        Hit(Attacker(s => s.Add(StatTarget.MagicalPenetration, 30f)), target, kind: DamageKind.Magical)
            .Damage.Should().Be(defended + 30);
        Hit(Attacker(s => s.Add(StatTarget.MagicalPenetration, 30f)), target).Damage.Should().Be(defended);
    }

    [Test]
    public void Modifiers_apply_after_the_defence_and_the_critical()
    {
        var target = new StatBlock();
        var bare = CombatFormulas.DefendedDamage(10, 1000f, 0f);

        Hit(Attacker(), target, new HitModifiers(Flat: 100, Ratio: 0.5f)).Damage.Should().Be((int)((bare + 100) * 1.5f));
        Hit(Attacker(), target, new HitModifiers(StateFlat: -100, StateRatio: -0.5f)).Damage.Should().Be((int)((bare - 100) * 0.5f));
        var critical = Hit(Attacker(), target, new HitModifiers(CriticalBonus: 60), dice: 60);
        critical.Flags.Should().Be(HitFlags.Critical);
        critical.Damage.Should().Be(bare * 2);
        Hit(Attacker(), target, dice: 60).Flags.Should().Be(HitFlags.None);
    }
}
