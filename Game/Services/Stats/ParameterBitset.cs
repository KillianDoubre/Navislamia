using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services.Stats;

public static class ParameterBitset
{
    private static readonly StatTarget[] Targets =
    {
        StatTarget.Strength,
        StatTarget.Vitality,
        StatTarget.Agility,
        StatTarget.Dexterity,
        StatTarget.Intelligence,
        StatTarget.Wisdom,
        StatTarget.Luck,
        StatTarget.AttackPointRight,
        StatTarget.MagicPoint,
        StatTarget.Defence,
        StatTarget.MagicDefence,
        StatTarget.AttackSpeed,
        StatTarget.CastingSpeed,
        StatTarget.MoveSpeed,
        StatTarget.AccuracyRight,
        StatTarget.MagicAccuracy,
        StatTarget.Critical,
        StatTarget.BlockChance,
        StatTarget.BlockDefence,
        StatTarget.Avoid,
        StatTarget.MagicAvoid,
        StatTarget.MaxHp,
        StatTarget.MaxMp,
        StatTarget.MaxStamina,
        StatTarget.HpRegenPoint,
        StatTarget.MpRegenPoint,
        StatTarget.None,
        StatTarget.HpRegenPercentage,
        StatTarget.MpRegenPercentage,
        StatTarget.None,
        StatTarget.MaxWeight,
        StatTarget.None
    };

    /// <summary>
    /// The second mask past the resistances (<c>StructState::FLAG_ET_*</c>, <c>StructMisc.h</c>). An amplifier of the
    /// four defence flags adds percent points to their ratio instead (<c>ampParameter2</c>). Bit 8 (attack range) only
    /// counts for a bow and bits 14-27 (elemental damage) are no stat: the 7.3 data uses none of them.
    /// </summary>
    private static readonly (int Bit, StatTarget Flat, StatTarget Ratio)[] SecondTargets =
    {
        (9, StatTarget.PerfectBlock, StatTarget.None),
        (10, StatTarget.PhysicalDefIgnore, StatTarget.PhysicalDefIgnoreRatio),
        (11, StatTarget.MagicalDefIgnore, StatTarget.MagicalDefIgnoreRatio),
        (12, StatTarget.PhysicalPenetration, StatTarget.PhysicalPenetrationRatio),
        (13, StatTarget.MagicalPenetration, StatTarget.MagicalPenetrationRatio),
        (28, StatTarget.CriticalPower, StatTarget.None)
    };

    private const int HpRegenStopBit = 29;
    private const int MpRegenStopBit = 30;

    public static bool IsParameter(StatTarget target) => target is >= StatTarget.Strength and <= StatTarget.Luck;

    /// <summary>The stats of the second mask: <see cref="DecodeResistance"/> and <see cref="SecondTargets"/>.</summary>
    public static IReadOnlyList<StatTarget> DecodeSecond(uint mask)
    {
        var targets = new List<StatTarget>(DecodeResistance(mask));
        foreach (var (bit, flat, _) in SecondTargets)
        {
            if ((mask & (1u << bit)) != 0)
            {
                targets.Add(flat);
            }
        }

        return targets;
    }

    /// <summary>
    /// One <c>(mask, base, per level)</c> triplet as effects: <c>incParameter</c>/<c>ampParameter</c> for the first mask,
    /// <c>incParameter2</c>/<c>ampParameter2</c> for the <paramref name="second"/>.
    /// </summary>
    public static IReadOnlyList<StateEffectTemplate> Templates(decimal mask, bool second, decimal amount, decimal perLevel,
        bool amplify)
    {
        if (mask <= 0 || mask > uint.MaxValue)
        {
            return Array.Empty<StateEffectTemplate>();
        }

        var bits = (uint)mask;
        var templates = new List<StateEffectTemplate>();
        if (second)
        {
            if ((bits & (1u << HpRegenStopBit)) != 0) templates.Add(new StateEffectTemplate(StatTarget.HpRegenStop, 1f, 0f, false));
            if ((bits & (1u << MpRegenStopBit)) != 0) templates.Add(new StateEffectTemplate(StatTarget.MpRegenStop, 1f, 0f, false));
        }

        if (amount == 0m && perLevel == 0m)
        {
            return templates;
        }

        foreach (var target in second ? DecodeSecond(bits) : Decode(bits))
        {
            var ratio = amplify && second ? RatioOf(target) : StatTarget.None;
            templates.Add(ratio == StatTarget.None
                ? new StateEffectTemplate(target, (float)amount, (float)perLevel, amplify)
                : new StateEffectTemplate(ratio, (float)amount * 100f, (float)perLevel * 100f, false));
        }

        return templates;
    }

    /// <summary>Adds <paramref name="value"/> to every target of a mask, the seven stats or the attributes only.</summary>
    public static void Add(StatBlock block, uint mask, float value, bool parameters)
    {
        foreach (var target in Decode(mask))
        {
            if (IsParameter(target) == parameters)
            {
                block.Add(target, value);
            }
        }
    }

    private static StatTarget RatioOf(StatTarget target)
    {
        foreach (var (_, flat, ratio) in SecondTargets)
        {
            if (flat == target)
            {
                return ratio;
            }
        }

        return StatTarget.None;
    }

    // ParameterB bits 0..6 are the seven elemental resistances (StructMisc.h).
    public static IReadOnlyList<StatTarget> DecodeResistance(uint mask)
    {
        var targets = new List<StatTarget>();
        for (var element = 0; element < 7; element++)
            if ((mask & (1u << element)) != 0)
                targets.Add((StatTarget)((int)StatTarget.NoneResistance + element));
        return targets;
    }

    public static StatTarget Resolve(int bit)
    {
        return bit >= 0 && bit < Targets.Length ? Targets[bit] : StatTarget.None;
    }

    public static IReadOnlyList<StatTarget> Decode(uint mask)
    {
        if (mask == 0)
        {
            return Array.Empty<StatTarget>();
        }

        List<StatTarget> targets = null;
        for (var bit = 0; bit < Targets.Length; bit++)
        {
            if ((mask & (1u << bit)) == 0 || Targets[bit] == StatTarget.None)
            {
                continue;
            }

            targets ??= new List<StatTarget>();
            targets.Add(Targets[bit]);
        }

        return (IReadOnlyList<StatTarget>)targets ?? Array.Empty<StatTarget>();
    }
}
