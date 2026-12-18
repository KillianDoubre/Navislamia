using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The order of the official <c>StructCreature::CalculateStat</c>: amplifiers summed, on the whole attribute.</summary>
[TestFixture]
public class StatCalculatorOrderTests
{
    private const int Job = StatCatalogTestFactory.KnownJob;

    private static StatCalculatorInput Input(int level = 10) => new(Job, new[] { (Job, 0) }, level, Array.Empty<StatEffect>());

    private static StatBlock Compute(StatCalculatorInput input) =>
        new StatCalculator(StatCatalogTestFactory.Create()).Compute(input).Total;

    private static StatEffect Amp(StatTarget target, float ratio) => new(target, ratio, true);
    private static StatEffect Add(StatTarget target, float value) => new(target, value, false);

    [Test]
    public void Amplifiers_of_every_source_are_summed_then_multiply_the_whole_attribute()
    {
        var naked = Compute(Input());
        var stats = Compute(Input() with
        {
            ItemEffects = new[] { Add(StatTarget.Defence, 100f), Amp(StatTarget.Defence, 0.10f) },
            PassiveEffects = new[] { Amp(StatTarget.Defence, 0.20f) },
            BuffEffects = new[] { Amp(StatTarget.Defence, 0.30f) }
        });

        stats.Defence.Should().BeApproximately((naked.Defence + 100f) * 1.6f, 0.01f,
            "the part vitality gives is amplified too, and 10 + 20 + 30 % make 60 %");
    }

    [Test]
    public void Parameter_amplifiers_are_summed_and_feed_the_derived_attributes()
    {
        var naked = Compute(Input());
        var stats = Compute(Input() with
        {
            PassiveEffects = new[] { Add(StatTarget.Vitality, 8f), Amp(StatTarget.Vitality, 0.5f) },
            BuffEffects = new[] { Amp(StatTarget.Vitality, 0.5f) }
        });

        stats.Vitality.Should().BeApproximately((naked.Vitality + 8f) * 2f, 0.01f);
        stats.MaxHp.Should().BeApproximately(20 * 10 + 33f * stats.Vitality, 0.1f);
    }

    [Test]
    public void The_official_bounds_hold()
    {
        var stats = Compute(Input() with
        {
            BuffEffects = new[]
            {
                Add(StatTarget.AttackSpeed, -1000f), Add(StatTarget.MoveSpeed, -1000f), Add(StatTarget.Critical, 500f),
                Add(StatTarget.Avoid, -1000f), Add(StatTarget.MagicAvoid, -1000f), Add(StatTarget.Strength, -1000f)
            }
        });

        stats.AttackSpeed.Should().Be(10f);
        stats.MoveSpeed.Should().Be(10f);
        stats.Critical.Should().Be(100f);
        stats.Avoid.Should().Be(0f);
        stats.MagicAvoid.Should().Be(0f);
        stats.Strength.Should().Be(0f);
    }

    [Test]
    public void A_parameter_based_passive_reads_the_attributes_before_any_of_them()
    {
        // 31109: P.Def += 6 % of itself per level, max HP += 0.8 × avoid per level.
        var effects = new[]
        {
            new ParamBasedEffect(ParamSource.Self, 512, 0, 512, 0.06f, 0, 0f),
            new ParamBasedEffect(ParamSource.Self, 524288, 0, 2097152, 0.8f, 0, 0f),
            new ParamBasedEffect(ParamSource.Self, 512, 0, 512, 0.06f, 0, 0f)
        };
        var naked = Compute(Input());
        var stats = Compute(Input() with { ParamEffects = effects });

        stats.Defence.Should().BeApproximately(naked.Defence * 1.12f, 0.01f, "both read the defence before either");
        stats.MaxHp.Should().BeApproximately(naked.MaxHp + 0.8f * naked.Avoid, 0.01f);
    }

    [Test]
    public void A_parameter_based_stat_reads_stats_only_and_feeds_the_derived_attributes()
    {
        // STR += 50 % of INT; the attribute sources of the same effect are ignored for a stat.
        var stats = Compute(Input() with
        {
            ParamEffects = new[] { new ParamBasedEffect(ParamSource.Self, 16 | 512, 0, 1, 0.5f, 0, 0f) }
        });
        var naked = Compute(Input());

        stats.Strength.Should().BeApproximately(naked.Strength + 0.5f * naked.Intelligence, 0.01f);
        stats.AttackPointRight.Should().BeApproximately(naked.AttackPointRight + 2.8f * 0.5f * naked.Intelligence, 0.01f);
    }

    [Test]
    public void Max_hp_amplifiers_come_after_the_parameter_based_part()
    {
        var naked = Compute(Input());
        var stats = Compute(Input() with
        {
            PassiveEffects = new[] { Amp(StatTarget.MaxHp, 0.5f) },
            ParamEffects = new[] { new ParamBasedEffect(ParamSource.Self, 2097152, 0, 2097152, 0.1f, 0, 0f) }
        });

        stats.MaxHp.Should().BeApproximately(naked.MaxHp * 1.1f * 1.5f, 0.1f);
    }

    [Test]
    public void A_summon_based_passive_needs_the_summon_out()
    {
        // 41517: STR and INT += 2 % per level of the summon's vitality.
        var effects = new[] { new ParamBasedEffect(ParamSource.MainSummon, 2, 0, 17, 0.02f, 0, 0f) };
        var naked = Compute(Input());

        Compute(Input() with { ParamEffects = effects }).Strength.Should().Be(naked.Strength);
        var stats = Compute(Input() with { ParamEffects = effects, MainSummon = new StatBlock { Vitality = 200f } });
        stats.Strength.Should().BeApproximately(naked.Strength + 4f, 0.001f);
        stats.Intelligence.Should().BeApproximately(naked.Intelligence + 4f, 0.001f);
    }

    [Test]
    public void The_second_mask_reaches_penetration_and_defence_ignore()
    {
        var naked = Compute(Input());
        // 31218 and 41217: B targets 1024 (ignore P.Def) and 4096 (P. penetration).
        var stats = Compute(Input() with
        {
            ParamEffects = new[] { new ParamBasedEffect(ParamSource.Self, 12, 0, 0, 0f, 1024 | 4096, 0.5f) }
        });

        var expected = 0.5f * (naked.Agility + naked.Dexterity);
        stats.PhysicalDefIgnore.Should().BeApproximately(expected, 0.01f);
        stats.PhysicalPenetration.Should().BeApproximately(expected, 0.01f);
    }

    [TestCase(1, 0.755f, 0.90f, 0.91f, 0.46f)]
    [TestCase(10, 0.80f, 0.99f, 1.00f, 0.64f)]
    public void Two_weapons_scale_with_the_expert_skill(int mastery, float speed, float accuracy, float right, float left)
    {
        var naked = Compute(Input());
        var stats = Compute(Input() with { DualWieldMastery = mastery, LeftHandDelta = new WeaponContribution(20f, 4f, 0f) });

        stats.AttackSpeed.Should().BeApproximately(naked.AttackSpeed * speed, 0.01f);
        stats.AccuracyRight.Should().BeApproximately(naked.AccuracyRight * accuracy, 0.01f);
        stats.AccuracyLeft.Should().BeApproximately((naked.AccuracyRight + 4f) * accuracy, 0.01f);
        stats.AttackPointRight.Should().BeApproximately(naked.AttackPointRight * right, 0.01f);
        stats.AttackPointLeft.Should().BeApproximately((naked.AttackPointRight + 20f) * left, 0.01f);
    }

    [Test]
    public void The_masks_follow_the_official_flags()
    {
        ParameterBitset.Resolve(30).Should().Be(StatTarget.MaxWeight, "FLAG_MAX_WEIGHT is bit 30, bit 29 is unused");
        ParameterBitset.Resolve(29).Should().Be(StatTarget.None);

        Targets(268435456u, false).Should().Equal(StatTarget.CriticalPower);
        Targets(512u | 12288u, false).Should().Equal(StatTarget.PerfectBlock, StatTarget.PhysicalPenetration, StatTarget.MagicalPenetration);
        var ratio = ParameterBitset.Templates(3072, true, 0m, 0.03m, true).Select(t => t.Resolve(2)).ToArray();
        ratio.Select(e => e.Target).Should().Equal(StatTarget.PhysicalDefIgnoreRatio, StatTarget.MagicalDefIgnoreRatio);
        ratio.Should().OnlyContain(e => !e.IsPercent && Math.Abs(e.Value - 6f) < 0.001f, "an amplifier adds percent points");
    }

    [Test]
    public void The_regeneration_stop_flags_need_no_value()
    {
        ParameterBitset.Templates(536870912, true, 0m, 0m, false).Single().Resolve(1)
            .Should().Be(new StatEffect(StatTarget.HpRegenStop, 1f, false));
        ParameterBitset.Templates(1073741824, true, 0m, 0m, false).Single().Resolve(1).Target.Should().Be(StatTarget.MpRegenStop);
    }

    private static IEnumerable<StatTarget> Targets(uint mask, bool percent) =>
        ParameterBitset.Templates(mask, true, 1m, 0m, percent).Select(t => t.Target);
}
