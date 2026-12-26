using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services.Stats;

public readonly record struct StatCalculatorInput(
    int Job,
    IReadOnlyList<(int Job, int JobLevel)> JobHistory,
    int Level,
    IReadOnlyList<StatEffect> ItemEffects,
    IReadOnlyList<StatEffect> PassiveEffects = null,
    IReadOnlyList<StatEffect> BuffEffects = null,
    IReadOnlyList<StatEffect> TitleEffects = null,
    IReadOnlyList<StatEffect> BeltEffects = null,
    IReadOnlyList<ParamBasedEffect> ParamEffects = null,
    StatBlock MainSummon = null,
    int DualWieldMastery = 0,
    WeaponContribution LeftHandDelta = default,
    bool UsesBow = false);

/// <summary>The flat attack, accuracy and attack speed of a weapon, which count for its own hand only.</summary>
public readonly record struct WeaponContribution(float Attack, float Accuracy, float Speed)
{
    public static WeaponContribution operator -(WeaponContribution a, WeaponContribution b) =>
        new(a.Attack - b.Attack, a.Accuracy - b.Accuracy, a.Speed - b.Speed);
}

public readonly record struct CharacterStatResult(StatBlock Total, StatBlock ByItem);

public class StatCalculator
{
    private const int JobLevelRanges = 3;
    private const float DefaultMaxStamina = 500000f;

    private readonly IStatCatalog _catalog;

    public StatCalculator(IStatCatalog catalog)
    {
        _catalog = catalog;
    }

    public CharacterStatResult Compute(StatCalculatorInput input)
    {
        var total = new StatBlock();
        ApplyBaseStats(input.Job, total);
        ApplyJobLevelBonus(input.JobHistory, total);

        var sums = new StatEffectSums().Add(input.ItemEffects).Add(input.PassiveEffects).Add(input.BuffEffects)
            .Add(input.TitleEffects).Add(input.BeltEffects);
        var level = Math.Max(1, input.Level);
        Run(total, sums, block =>
        {
            SeedFromLevel(level, block);
            ApplyDerivedBonuses(block, input.UsesBow);
        }, input.ParamEffects, (ParamSource.MainSummon, input.MainSummon));
        if (input.DualWieldMastery > 0)
        {
            ApplyDualWield(total, input.DualWieldMastery,
                input.LeftHandDelta.Attack * (1f + sums.Amplifier(StatTarget.AttackPointRight)),
                input.LeftHandDelta.Accuracy * (1f + sums.Amplifier(StatTarget.AccuracyRight)),
                input.LeftHandDelta.Speed * (1f + sums.Amplifier(StatTarget.AttackSpeed)));
        }

        var byItem = new StatBlock();
        ApplyEffects(byItem, input.ItemEffects);

        return new CharacterStatResult(total, byItem);
    }

    /// <summary>
    /// The official order of <c>StructCreature::CalculateStat</c>, for a player, a summon and a monster alike, over a
    /// <paramref name="block"/> that holds the base stats: flat stats, their summed amplifiers, the parameter based stats,
    /// then <paramref name="derive"/> (<c>calcAttribute</c>), the flat attributes, their summed amplifiers on the whole
    /// attribute, the parameter based attributes and last the amplifiers of max HP and MP. <paramref name="others"/> are
    /// the stats a <see cref="ParamSource"/> other than the creature itself reads.
    /// </summary>
    internal static void Run(StatBlock block, StatEffectSums sums, Action<StatBlock> derive,
        IReadOnlyList<ParamBasedEffect> paramEffects = null, params (ParamSource Source, StatBlock Block)[] others)
    {
        sums.ApplyParameters(block);
        var before = block.Copy();
        ApplyParamBased(block, before, paramEffects, others, parameters: true);
        foreach (var target in Parameters)
        {
            if (block.Get(target) < 0f)
            {
                block.Add(target, -block.Get(target));
            }
        }

        derive(block);
        sums.ApplyAttributes(block);

        if (paramEffects is { Count: > 0 })
        {
            // Both passes read the values before any parameter based effect (m_StatBeforeParamBasedCalc, m_AttrBefore…).
            var source = block.Copy();
            foreach (var target in Parameters)
            {
                source.Add(target, before.Get(target) - source.Get(target));
            }

            ApplyParamBased(block, source, paramEffects, others, parameters: false);
        }

        block.AccuracyLeft = block.AccuracyRight;
        sums.ApplyVitalAmplifiers(block);

        block.AttackSpeed = Math.Max(block.AttackSpeed, 10f);
        block.MoveSpeed = Math.Max(block.FixedMoveSpeed > 0f ? block.FixedMoveSpeed : block.MoveSpeed, 10f);
        block.Critical = Math.Min(block.Critical, 100f);
        block.Avoid = Math.Max(block.Avoid, 0f);
        block.MagicAvoid = Math.Max(block.MagicAvoid, 0f);
    }

    private static readonly StatTarget[] Parameters =
    {
        StatTarget.Strength, StatTarget.Vitality, StatTarget.Dexterity, StatTarget.Agility, StatTarget.Intelligence,
        StatTarget.Wisdom, StatTarget.Luck
    };

    private static void ApplyParamBased(StatBlock block, StatBlock own, IReadOnlyList<ParamBasedEffect> effects,
        (ParamSource Source, StatBlock Block)[] others, bool parameters)
    {
        if (effects is null)
        {
            return;
        }

        foreach (var effect in effects)
        {
            var source = effect.Source is ParamSource.Self or ParamSource.Summon ? own : Find(others, effect.Source);
            if (source is null)
            {
                continue;
            }

            var sum = effect.Sum(source, parametersOnly: parameters);
            ParameterBitset.Add(block, effect.TargetA, sum * effect.RatioA, parameters);
            if (parameters)
            {
                continue;
            }

            foreach (var target in ParameterBitset.DecodeSecond(effect.TargetB))
            {
                block.Add(target, sum * effect.RatioB);
            }
        }
    }

    private static StatBlock Find((ParamSource Source, StatBlock Block)[] others, ParamSource source)
    {
        foreach (var other in others)
        {
            if (other.Source == source)
            {
                return other.Block;
            }
        }

        return null;
    }

    /// <summary>
    /// <c>applyDoubleWeaponEffect</c>: two weapons slow the swings and weaken both hands, less with the level of the
    /// expert skill (1181, 61010, 61015); the left hand has its own weapon in place of the right one.
    /// </summary>
    private static void ApplyDualWield(StatBlock block, int mastery, float leftAttack, float leftAccuracy,
        float leftSpeed)
    {
        var accuracy = 0.89f + 0.01f * mastery;
        block.AttackPointLeft = Math.Max(0f, block.AttackPointRight + leftAttack) * (0.44f + 0.02f * mastery);
        block.AccuracyLeft = Math.Max(0f, block.AccuracyRight + leftAccuracy) * accuracy;
        block.AttackPointRight *= 0.90f + 0.01f * mastery;
        block.AccuracyRight *= accuracy;
        // The swings alternate at the mean of both hands' speeds.
        block.AttackSpeed = Math.Max(10f, block.AttackSpeed + leftSpeed / 2f) * (0.75f + 0.005f * mastery);
    }

    private void ApplyBaseStats(int job, StatBlock block)
    {
        if (!_catalog.TryGetBaseStats(job, out var stats))
        {
            return;
        }

        ApplyBaseStats(stats, block);
    }

    internal static void ApplyBaseStats(StatBaseStats stats, StatBlock block)
    {
        block.StatId = stats.StatId;
        block.Strength = stats.Strength;
        block.Vitality = stats.Vitality;
        block.Dexterity = stats.Dexterity;
        block.Agility = stats.Agility;
        block.Intelligence = stats.Intelligence;
        block.Wisdom = stats.Wisdom;
        block.Luck = stats.Luck;
    }

    private void ApplyJobLevelBonus(IReadOnlyList<(int Job, int JobLevel)> history, StatBlock block)
    {
        if (history is null)
        {
            return;
        }

        Span<int> parts = stackalloc int[JobLevelRanges];
        foreach (var (job, jobLevel) in history)
        {
            if (!_catalog.TryGetJobBonus(job, out var bonus))
            {
                continue;
            }

            JobLevelBonusCurve.FillLevelParts(jobLevel, parts);
            foreach (var entry in bonus.Entries)
            {
                block.Add(entry.Target, JobLevelBonusCurve.SumProduct(entry.PerLevel, parts) + entry.Default);
            }
        }
    }

    internal static void SeedFromLevel(int level, StatBlock block)
    {
        block.AttackPointRight = level;
        block.AccuracyRight = level;
        block.AccuracyLeft = level;
        block.MagicPoint = level;
        block.Defence = level;
        block.Avoid = level;
        block.MagicAccuracy = level;
        block.MagicDefence = level;
        block.MagicAvoid = level;

        block.AttackSpeed = 100;
        block.MoveSpeed = 120;
        block.CastingSpeed = 100;
        block.CoolTimeSpeed = 100;
        block.Critical = 3;
        block.CriticalPower = 80;
        block.PerfectBlock = 20;
        block.AttackRange = 50;

        block.HpRegenPercentage = 5;
        block.MpRegenPercentage = 5;
        block.HpRegenPoint = 48 + 2 * level;
        block.MpRegenPoint = 48 + 2 * level;

        block.MaxWeight = 10 * level;
        block.MaxHp = 20 * level;
        block.MaxMp = 20 * level;
        block.MaxStamina = DefaultMaxStamina;
        // onBeforeCalculateStat: lak is stored by a worn chaos necklace only (IItemStatCatalog.GetChaosCapacity).
        block.MaxChaos = 0f;
    }

    /// <summary>Effects alone on a block: every flat bonus, then the summed amplifiers.</summary>
    internal static void ApplyEffects(StatBlock block, params IReadOnlyList<StatEffect>[] sources)
    {
        var sums = new StatEffectSums();
        foreach (var effects in sources)
        {
            sums.Add(effects);
        }

        sums.ApplyParameters(block);
        sums.ApplyAttributes(block);
        sums.ApplyVitalAmplifiers(block);
    }

    /// <summary><c>calcAttribute</c>; a bow or a crossbow shoots with agility and dexterity (<c>GetBowAttackPoint</c>).</summary>
    internal static void ApplyDerivedBonuses(StatBlock block, bool usesBow = false)
    {
        block.AttackPointRight += usesBow ? 1.2f * block.Agility + 2.2f * block.Dexterity : 2.8f * block.Strength;
        block.AccuracyRight += 0.5f * block.Dexterity;
        block.AccuracyLeft = block.AccuracyRight;
        block.MagicPoint += 2f * block.Intelligence;
        block.Defence += 1.6f * block.Vitality;
        block.Avoid += 0.5f * block.Agility;
        block.AttackSpeed += 0.1f * block.Agility;
        block.MagicAccuracy += 0.4f * block.Wisdom + 0.1f * block.Dexterity;
        block.MagicDefence += 2f * block.Wisdom;
        block.MagicAvoid += 0.5f * block.Wisdom;
        block.Critical += block.Luck / 5f;
        block.MpRegenPoint += 4.1f * block.Wisdom;
        block.MaxWeight += 10f * block.Strength;
        block.ItemChance += block.Luck / 5f;
        block.MaxHp += 33f * block.Vitality;
        block.MaxMp += 30f * block.Intelligence;
    }
}
