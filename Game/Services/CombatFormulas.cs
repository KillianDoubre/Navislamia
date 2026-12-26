using System;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>
/// <c>ATTACK_INFO__FLAG</c>: what became of a hit. The same values travel in the <c>flag</c> of a skill's
/// <c>HIT_DAMAGE_INFO</c> (NGemity <c>Skill.cpp:117-126</c>).
/// </summary>
[Flags]
public enum HitFlags : byte
{
    None = 0,
    PerfectBlock = 1,
    Block = 2,
    Miss = 4,
    Critical = 8
}

/// <summary><c>IGNORE_*</c> of a <c>DamageMessage</c>: the steps a hit skips.</summary>
[Flags]
public enum HitIgnore
{
    None = 0,
    Defence = 1,
    Avoid = 2,
    Block = 4,
    Critical = 8
}

public enum DamageKind
{
    Physical,
    Magical
}

/// <summary>The outcome of one hit: the damage dealt (0 on a miss or a perfect block) and its flags.</summary>
public readonly record struct HitResult(int Damage, HitFlags Flags);

/// <summary>The fight-relevant part of a <see cref="StatBlock"/>, for one side of a hit.</summary>
public readonly record struct Combatant(
    int Level,
    float AttackPoint,
    float MagicPoint,
    float Defence,
    float MagicDefence,
    float Accuracy,
    float Avoid,
    float MagicAccuracy,
    float MagicAvoid,
    float Critical,
    float CriticalPower,
    float BlockChance,
    float BlockDefence,
    float PerfectBlock,
    StatBlock Resistances = null)
{
    public static Combatant From(StatBlock stats, int level) => new(
        level,
        stats.AttackPointRight,
        stats.MagicPoint,
        stats.Defence,
        stats.MagicDefence,
        stats.AccuracyRight,
        stats.Avoid,
        stats.MagicAccuracy,
        stats.MagicAvoid,
        stats.Critical,
        stats.CriticalPower,
        stats.BlockChance,
        stats.BlockDefence,
        stats.PerfectBlock,
        stats);
}

/// <summary>The dice a hit rolls; scripted in the tests.</summary>
public interface ICombatRandom
{
    /// <summary>A value in <c>[0, maxExclusive)</c>, the reference's <c>rand() % maxExclusive</c>.</summary>
    int Next(int maxExclusive);
}

public sealed class CombatRandom : ICombatRandom
{
    public static readonly CombatRandom Shared = new();

    public int Next(int maxExclusive) => Random.Shared.Next(maxExclusive);
}

/// <summary>
/// The official damage rules, from <c>DamageCalculator</c> in the Epic 7 server
/// (<c>CaptainHerlockServer.exe</c> 2012-11 with its PDB): <c>CalculateDirectDamageWithDefence</c>
/// (<c>0x14038ab20</c>), <c>SimulateDamageCalculation</c> (<c>0x14038ad40</c>) and
/// <c>SimulateAndCheckBlocking</c> (<c>0x14038a8d0</c>). NGemity's <c>Unit::CalcDamage</c> has the same
/// defence formula.
/// </summary>
public static class CombatFormulas
{
    /// <summary>
    /// Elemental resistance, after critical and before mana shield, exactly as the official server computes it:
    /// <c>calculator.resist.amp -= GetElementalResist(element) / 300</c> (<c>StructCreature::ProvideTargetInfo</c>,
    /// <c>StructCreature.cpp:6781</c>), where <c>GetElementalResist</c> returns the <b>int</b>
    /// <c>m_Resist.nResist[element]</c> (<c>StructCreature.h:833</c>). The division is therefore an integer
    /// division: under 300 points the multiplier stays 1 and resistance does nothing, from 300 to 599 it is 0 and
    /// the hit is absorbed whole, and -300 or less doubles (and more) the damage.
    /// <para>
    /// <b>Known official bug, reproduced on purpose</b> (decision of 2026-12-15): the official source carries its
    /// own TODO above that line — "running the formula below always yields calculator.resist.amp = 1.0f; the
    /// behaviour is carried over as is for now, but it is most likely a bug, to be fixed later". The intended
    /// formula is the proportional <c>1 - resistance / 300.0</c>; it was what this repository applied until that
    /// decision. Do not "fix" it here without a new decision.
    /// </para>
    /// </summary>
    public static int ResistedDamage(int damage, float resistance)
    {
        if (damage <= 0) return 0;
        // m_Resist.nResist is an int: the points are truncated toward zero, then divided by 300 in integers.
        var amp = 1L - (long)(int)resistance / 300;
        return (int)Math.Min(int.MaxValue, Math.Max(0L, damage * amp));
    }

    /// <summary>The floor the attack interval divides by, so a crushing slow cannot divide by zero.</summary>
    public const float MinimumAttackSpeed = 10f;

    /// <summary>
    /// The time between two swings, in ar_time ticks (10 ms): <c>100 / attackSpeed × 115</c>
    /// (<c>Unit::GetAttackInterval</c>). The base speed of 100 swings every 1.15 s.
    /// </summary>
    public static uint AttackIntervalTicks(float attackSpeed) =>
        (uint)(100f / Math.Max(attackSpeed, MinimumAttackSpeed) * 115f);

    /// <summary>
    /// The chance out of 100 that a hit lands: <c>7 + max(10, 88 + 2 × (attacker − target level)) ×
    /// accuracy / avoid + bonus</c>, and a sure hit against a target with no avoid.
    /// </summary>
    public static int HitChance(int attackerLevel, int targetLevel, float accuracy, float avoid, int bonus)
    {
        if (avoid <= 0f)
        {
            return 100;
        }

        var levelFactor = Math.Max(10, 88 + 2 * (attackerLevel - targetLevel));
        return (int)(7f + levelFactor * (accuracy / avoid) + bonus);
    }

    /// <summary>
    /// The damage left after defence: <c>level × 1.7 × max(1 − 0.4 × def/atk, 0.3) +
    /// atk × max(1 − 0.5 × def/atk, 0.05)</c>, at least 1. The attack is floored at 1 so the ratio
    /// stays finite.
    /// </summary>
    public static int DefendedDamage(int attackerLevel, float damage, float defence)
    {
        var attack = Math.Max(damage, 1f);
        var ratio = defence / attack;
        var result = attackerLevel * 1.7f * Math.Max(1f - 0.4f * ratio, 0.3f)
                     + attack * Math.Max(1f - 0.5f * ratio, 0.05f);
        return Math.Max(1, (int)result);
    }

    /// <summary>
    /// One hit, in the official order: the hit roll, the block roll (physical only, and only for a target
    /// that can block), the critical roll, then the defence and the ±5 % spread.
    /// </summary>
    public static HitResult Resolve(in Combatant attacker, in Combatant target, float baseDamage,
        DamageKind kind, int accuracyBonus, int criticalBonus, ICombatRandom random, int element = 0,
        HitModifiers modifiers = default, HitIgnore ignore = HitIgnore.None)
    {
        var physical = kind == DamageKind.Physical;

        var (accuracy, avoid) = physical
            ? (attacker.Accuracy, target.Avoid)
            : (attacker.MagicAccuracy, target.MagicAvoid);
        if (avoid > 0f && (ignore & HitIgnore.Avoid) == 0)
        {
            var chance = HitChance(attacker.Level, target.Level, accuracy, avoid, accuracyBonus);
            if (random.Next(100) > chance)
            {
                return new HitResult(0, HitFlags.Miss);
            }
        }

        var flags = HitFlags.None;
        float defence;
        if (physical)
        {
            defence = target.Defence;
            // A block is a matter of defence: SimulateAndCheckBlocking asks for both flags.
            if (target.BlockChance > 0f && (ignore & (HitIgnore.Block | HitIgnore.Defence)) == 0 && random.Next(100) < target.BlockChance)
            {
                if (random.Next(100) < target.PerfectBlock)
                {
                    return new HitResult(0, HitFlags.PerfectBlock);
                }

                flags |= HitFlags.Block;
                defence += target.BlockDefence;
            }
        }
        else
        {
            defence = target.MagicDefence;
        }

        // The critical roll comes before the spread (SimulateDamageCalculation draws them in that order);
        // both only multiply the defended damage, so the order matters for the dice, not the arithmetic.
        if ((ignore & HitIgnore.Critical) == 0 && random.Next(100) <= (int)(attacker.Critical + criticalBonus + modifiers.CriticalBonus))
        {
            flags |= HitFlags.Critical;
        }

        // CalculateActualDamage carries two damages through the same steps: the defended one, and the one no defence
        // took anything from, which the penetration gives a share of back at the very end.
        var multiplier = 1f + (random.Next(10001) - 5000) / 100000f;
        if ((flags & HitFlags.Critical) != 0)
        {
            multiplier *= 1f + attacker.CriticalPower / 100f;
        }

        var resistance = target.Resistances?.GetResistance(element) ?? 0f;
        var pierce = attacker.Resistances;
        defence = Math.Max(0f, (defence - (pierce?.Get(physical ? StatTarget.PhysicalDefIgnore : StatTarget.MagicalDefIgnore) ?? 0f))
            * (1f - (pierce?.Get(physical ? StatTarget.PhysicalDefIgnoreRatio : StatTarget.MagicalDefIgnoreRatio) ?? 0f) / 100f));
        if ((ignore & HitIgnore.Defence) != 0)
        {
            defence = 0f;
        }

        var damage = Modified(ResistedDamage(Math.Max(1, (int)(DefendedDamage(attacker.Level, baseDamage, defence) * multiplier)),
            resistance), modifiers);

        var penetration = pierce?.Get(physical ? StatTarget.PhysicalPenetration : StatTarget.MagicalPenetration) ?? 0f;
        var penetrationRatio = pierce?.Get(physical ? StatTarget.PhysicalPenetrationRatio : StatTarget.MagicalPenetrationRatio) ?? 0f;
        if (penetration > 0f || penetrationRatio > 0f)
        {
            // applyPenetration: what reduces the hit does not reduce what the penetration is measured against.
            var naked = Modified(ResistedDamage((int)(DefendedDamage(attacker.Level, baseDamage, 0f) * multiplier), resistance),
                new HitModifiers(0, Math.Max(0, modifiers.Flat), Math.Max(0f, modifiers.Ratio),
                    Math.Max(0, modifiers.StateFlat), Math.Max(0f, modifiers.StateRatio), modifiers.RuleRatio,
                    Math.Max(0f, modifiers.AdvantageRatio)));
            var taken = Math.Max(0, naked - damage);
            damage += (int)Math.Min(taken * (penetrationRatio / 100f) + penetration, taken);
        }

        return new HitResult(damage, flags);
    }

    /// <summary>The four steps of <see cref="HitModifiers"/>, each truncated, never under 0 at the end.</summary>
    private static int Modified(int damage, in HitModifiers modifiers)
    {
        if (modifiers.Flat != 0 || modifiers.Ratio != 0f)
        {
            damage = (int)((damage + modifiers.Flat) * (1f + modifiers.Ratio));
        }

        if (modifiers.RuleRatio != 0f)
        {
            damage = (int)(damage * (1m + Math.Round((decimal)modifiers.RuleRatio, 6)));
        }

        if (modifiers.StateFlat != 0 || modifiers.StateRatio != 0f)
        {
            damage = (int)((damage + modifiers.StateFlat) * (1f + modifiers.StateRatio));
        }

        if (modifiers.AdvantageRatio != 0f)
        {
            damage = (int)(damage * (1f + modifiers.AdvantageRatio));
        }

        return Math.Max(0, damage);
    }
}
