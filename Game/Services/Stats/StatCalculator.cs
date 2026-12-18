using System;
using System.Collections.Generic;
using System.Linq;

namespace Navislamia.Game.Services.Stats;

public readonly record struct StatCalculatorInput(
    int Job,
    IReadOnlyList<(int Job, int JobLevel)> JobHistory,
    int Level,
    IReadOnlyList<StatEffect> ItemEffects,
    IReadOnlyList<StatEffect> PassiveEffects = null,
    IReadOnlyList<StatEffect> BuffEffects = null,
    IReadOnlyList<StatEffect> TitleEffects = null,
    IReadOnlyList<StatEffect> BeltEffects = null);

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

        var level = Math.Max(1, input.Level);
        SeedFromLevel(level, total);

        ApplyEffects(total, input.ItemEffects, input.PassiveEffects, input.BuffEffects, input.TitleEffects,
            input.BeltEffects?.Where(effect => Belt.BeltRules.IsParameter(effect.Target)).ToArray());

        var byItem = new StatBlock();
        ApplyEffects(byItem, input.ItemEffects, null);

        ApplyDerivedBonuses(total);
        if (input.BeltEffects is { Count: > 0 } belt)
        {
            // m_AttributeAmplifier multiplies the whole attribute, the part the parameters give included.
            ApplyEffects(total, belt.Where(effect => !Belt.BeltRules.IsParameter(effect.Target)).ToArray());
            total.AccuracyLeft = total.AccuracyRight;
        }

        return new CharacterStatResult(total, byItem);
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

    internal static void ApplyEffects(StatBlock block, params IReadOnlyList<StatEffect>[] sources)
    {
        Span<float> resistanceAmplifiers = stackalloc float[7];
        resistanceAmplifiers.Clear();
        foreach (var effects in sources)
        {
            if (effects is null)
            {
                continue;
            }

            foreach (var effect in effects)
            {
                if (!effect.IsPercent)
                {
                    block.Add(effect.Target, effect.Value);
                }
            }
        }

        foreach (var effects in sources)
        {
            if (effects is null)
            {
                continue;
            }

            foreach (var effect in effects)
            {
                if (effect.IsPercent)
                {
                    var element = (int)effect.Target - (int)StatTarget.NoneResistance;
                    if (element is >= 0 and < 7)
                        resistanceAmplifiers[element] += effect.Value;
                    else
                        block.Amplify(effect.Target, effect.Value);
                }
            }
        }
        for (var element = 0; element < 7; element++)
            block.Amplify((StatTarget)((int)StatTarget.NoneResistance + element), resistanceAmplifiers[element]);
    }

    internal static void ApplyDerivedBonuses(StatBlock block)
    {
        block.AttackPointRight += 2.8f * block.Strength;
        block.AccuracyRight += 0.5f * block.Dexterity;
        block.AccuracyLeft = block.AccuracyRight;
        block.MagicPoint += 2f * block.Intelligence;
        block.Defence += 1.6f * block.Vitality;
        block.Avoid += 0.5f * block.Agility;
        block.AttackSpeed += 0.1f * block.Agility;
        block.MagicAccuracy += 0.4f * block.Wisdom;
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
