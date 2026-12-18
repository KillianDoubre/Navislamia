using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services.Stats;

/// <summary>The part of a hit a passive judges: the <c>AttackType</c> of a <c>DamageMessage</c>.</summary>
public enum HitNature
{
    Swing,
    PhysicalSkill,
    MagicalSkill,

    /// <summary>A tick of a damaging state: only the chips answer it.</summary>
    State
}

/// <summary>
/// What passives, rules and states change in one hit: the critical chance, then, after the defence, the critical and the
/// resistance, four steps in the official order: <c>afterDefence</c> (the passives), <c>rule</c> (player against player),
/// <c>statePenalty</c> (the target's states) and <c>stateAdvantage</c> (the attacker's), each <c>(damage + flat) × ratio</c>.
/// The ratios are kept as their distance to 1, so the default value changes nothing.
/// </summary>
public readonly record struct HitModifiers(int CriticalBonus = 0, int Flat = 0, float Ratio = 0f, int StateFlat = 0,
    float StateRatio = 0f, float RuleRatio = 0f, float AdvantageRatio = 0f)
{
    public static readonly HitModifiers None = default;

    public HitModifiers With(HitModifiers other) => new(CriticalBonus + other.CriticalBonus, Flat + other.Flat,
        Ratio + other.Ratio, StateFlat + other.StateFlat, StateRatio + other.StateRatio, RuleRatio + other.RuleRatio,
        AdvantageRatio + other.AdvantageRatio);
}

/// <summary>What a hit's passives read of its target.</summary>
public readonly record struct HitTarget(IReadOnlyCollection<int> States, float HpPercent, int CreatureGroup);

/// <summary><c>SkillCostModifier</c>: flat and proportional changes of a skill's HP and MP cost.</summary>
public readonly record struct SkillCostModifier(float HpFlat, float MpFlat, float HpRatio, float MpRatio)
{
    public int Hp(float cost) => Apply(cost, HpFlat, HpRatio);

    public int Mp(float cost) => Apply(cost, MpFlat, MpRatio);

    private static int Apply(float cost, float flat, float ratio) => Math.Max(0, (int)((cost + flat) * (1f + ratio)));
}

/// <summary>HP and MP given back by a hit, as a share of its damage or flat and taken from the target.</summary>
public readonly record struct HitAbsorb(float HpRatio, float MpRatio, int HpSteal, int MpSteal);

/// <summary><c>m_fHealRatio</c> and its three neighbours: what the owner's heals are multiplied by, 1 without any passive.</summary>
public readonly record struct HealRatios(float Hp, float Mp, float HpByItem, float MpByItem)
{
    public static readonly HealRatios None = new(1f, 1f, 1f, 1f);
}

/// <summary>
/// The passives that are rules and not stats, as <c>CalculateStat.cpp</c> registers them and as the combat, the cast and
/// the experience read them. Every method takes the owner's rule passives (<see cref="ISkillPassiveCatalog.ResolveRule"/>).
/// </summary>
public static class PassiveModifiers
{
    /// <summary><c>EF_AMPLIFY_EXP_FOR_SUMMON</c>.</summary>
    public const int SummonExp = 32001;

    /// <summary><c>EF_INC_DAMAGE_BY_TARGET_STATE</c> (flat) and <c>EF_AMP_DAMAGE_BY_TARGET_STATE</c>.</summary>
    public const int IncreaseDamageByTargetState = 32031, AmplifyDamageByTargetState = 32032;

    /// <summary><c>EF_MODIFY_SKILL_COST</c>.</summary>
    public const int SkillCost = 32171;

    /// <summary><c>EF_RESIST_HARMFUL_STATE</c>.</summary>
    public const int ResistState = 32183;

    /// <summary><c>EF_MODIFY_SKILL_COOLTIME</c> (32192, e.g. Master of Time 31324).</summary>
    public const int SkillCooltime = 32192;

    /// <summary><c>EF_PET_PICKUP</c> (10047, loot-pet auto-pickup radius in meters: 46016–46018).</summary>
    public const int PetPickup = 10047;

    /// <summary><c>EF_INC/AMP_DAMAGE_INC_CRIT_RATE_BY_TARGET_HP_RATIO</c>.</summary>
    public const int IncreaseDamageOnLowHp = 32201, DamageOnLowHp = 32202;

    /// <summary><c>EF_ABSORB_DAMAGE</c> and <c>EF_STEAL_HP_MP</c>.</summary>
    public const int Absorb = 32211, Steal = 32212;

    /// <summary><c>EF_INCREASE_ENERGY_UNCONSUMPTION_RATE</c>.</summary>
    public const int EnergyUnconsumption = 32264;

    /// <summary><c>CREATURE_ALL</c>.</summary>
    private const int AnyGroup = 99;

    /// <summary><c>ApplySkillToCalculation</c>: the damage and critical passives judged on this hit's target.</summary>
    public static HitModifiers OnHit(IReadOnlyList<ActivePassive> rules, HitNature nature, HitTarget target, Func<int, int> roll)
    {
        var result = HitModifiers.None;
        if (rules is null)
        {
            return result;
        }

        foreach (var rule in rules)
        {
            switch (rule.EffectType)
            {
                case IncreaseDamageByTargetState or AmplifyDamageByTargetState when MatchesStates(rule, target.States):
                    result = result.With(Damage(rule.EffectType == IncreaseDamageByTargetState, rule.PerLevel(14 + 2 * (int)nature)));
                    break;
                case IncreaseDamageOnLowHp or DamageOnLowHp when target.HpPercent <= rule.PerLevel(0)
                                                                && MatchesGroup(rule, target.CreatureGroup) && roll(100) < rule.Var(10):
                    result = result.With(Damage(rule.EffectType == IncreaseDamageOnLowHp, rule.PerLevel(2 + 2 * (int)nature)))
                        .With(new HitModifiers(CriticalBonus: (int)rule.PerLevel(8)));
                    break;
            }
        }

        return result;
    }

    private static HitModifiers Damage(bool flat, float amount) =>
        flat ? new HitModifiers(Flat: (int)amount) : new HitModifiers(Ratio: amount);

    /// <summary><c>var0..var11</c> stop at the first 0; <c>var12 = 1</c> asks for all of them, anything else for one.</summary>
    private static bool MatchesStates(ActivePassive rule, IReadOnlyCollection<int> active)
    {
        var all = (int)rule.Var(12) == 1;
        for (var i = 0; i < 12 && (int)rule.Var(i) is var state and not 0; i++)
        {
            var present = active is not null && Contains(active, state);
            if (present != all)
            {
                return !all;
            }
        }

        return all;
    }

    private static bool Contains(IReadOnlyCollection<int> states, int wanted)
    {
        foreach (var state in states)
        {
            if (state == wanted)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesGroup(ActivePassive rule, int group)
    {
        for (var i = 11; i < 16 && (int)rule.Var(i) is var wanted and not 0; i++)
        {
            if (wanted == AnyGroup || wanted == group)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The cost changes for <paramref name="skillId"/>: <c>var9 = 1</c> is every skill, else the ids of <c>var10..</c>.</summary>
    public static SkillCostModifier CostOf(IReadOnlyList<ActivePassive> rules, int skillId)
    {
        float hp = 0f, mp = 0f, hpRatio = 0f, mpRatio = 0f;
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            if (rule.EffectType != SkillCost || !AppliesTo(rule, skillId))
            {
                continue;
            }

            hp += rule.PerLevel(0);
            mp += rule.PerLevel(2);
            hpRatio += rule.PerLevel(5);
            mpRatio += rule.PerLevel(7);
        }

        return new SkillCostModifier(hp, mp, hpRatio, mpRatio);
    }

    private static bool AppliesTo(ActivePassive rule, int skillId)
    {
        if ((int)rule.Var(9) == 1)
        {
            return true;
        }

        for (var i = 10; i < 20; i++)
        {
            if ((int)rule.Var(i) == skillId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The chance out of 100 of shrugging off <paramref name="stateId"/> once it has landed: six <c>(state, base, per level)</c>.</summary>
    public static float ResistChance(IReadOnlyList<ActivePassive> rules, int stateId)
    {
        var chance = 0f;
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            for (var i = 0; rule.EffectType == ResistState && i < 18; i += 3)
            {
                if (stateId != 0 && (int)rule.Var(i) == stateId)
                {
                    chance += rule.PerLevel(i + 1) * 100f;
                }
            }
        }

        return chance;
    }

    /// <summary>What a kill is worth to the summon that is out, and to the formed ones that are not.</summary>
    public static (float Active, float Inactive) SummonExpRatios(IReadOnlyList<ActivePassive> rules)
    {
        float active = 1f, inactive = 0f;
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            if (rule.EffectType == SummonExp)
            {
                active += rule.PerLevel(0);
                inactive += rule.PerLevel(2);
            }
        }

        return (active, inactive);
    }

    /// <summary>The chance out of 100 that a skill keeps the energy it costs.</summary>
    public static float EnergyKept(IReadOnlyList<ActivePassive> rules)
    {
        var chance = 0f;
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            if (rule.EffectType == EnergyUnconsumption)
            {
                chance += rule.PerLevel(0);
            }
        }

        return chance;
    }

    /// <summary>The heal ratios of <c>EF_INC_PARAM_AMPLIFY_HEAL</c>; <c>var16</c> extends them to the items.</summary>
    public static HealRatios Heals(IReadOnlyList<ActivePassive> rules)
    {
        var result = HealRatios.None;
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            if (rule.EffectType != SkillPassiveCatalog.ParameterAndHeal)
            {
                continue;
            }

            float hp = rule.PerLevel(12), mp = rule.PerLevel(14);
            var items = rule.Var(16) != 0f;
            result = new HealRatios(result.Hp + hp, result.Mp + mp, result.HpByItem + (items ? hp : 0f),
                result.MpByItem + (items ? mp : 0f));
        }

        return result;
    }

    /// <summary>
    /// The absorptions and thefts a landed hit of type <paramref name="attackType"/> brings: each passive has its weapon
    /// (<c>var8..var11</c>, 99 for any), its mask of attack types (<c>var4</c>) and its own chance (<c>var6 + level × var7</c>).
    /// </summary>
    public static HitAbsorb Absorbs(IReadOnlyList<ActivePassive> rules, int weapon, uint attackType, Func<int, int> roll)
    {
        var result = default(HitAbsorb);
        foreach (var rule in rules ?? Array.Empty<ActivePassive>())
        {
            if (rule.EffectType is not (Absorb or Steal) || ((uint)rule.Var(4) & attackType) != attackType
                || !MatchesWeapon(rule, weapon) || roll(100) >= (int)rule.PerLevel(6))
            {
                continue;
            }

            float hp = rule.PerLevel(0), mp = rule.PerLevel(2);
            result = rule.EffectType == Absorb
                ? result with { HpRatio = result.HpRatio + hp, MpRatio = result.MpRatio + mp }
                : result with { HpSteal = result.HpSteal + (int)hp, MpSteal = result.MpSteal + (int)mp };
        }

        return result;
    }

    private static bool MatchesWeapon(ActivePassive rule, int weapon)
    {
        if ((int)rule.Var(8) == AnyGroup)
        {
            return true;
        }

        for (var i = 8; weapon != 0 && i < 12; i++)
        {
            if ((int)rule.Var(i) == weapon)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Cooldown delta in seconds from <see cref="SkillCooltime"/> (32192) passives (<c>var1 × level</c>).</summary>
    public static decimal CooldownDeltaSeconds(IReadOnlyList<ActivePassive> passives)
    {
        if (passives is null || passives.Count == 0) return 0m;
        var delta = 0m;
        foreach (var passive in passives)
        {
            if (passive.EffectType == SkillCooltime)
            {
                delta += (decimal)passive.Var(1) * passive.Level;
            }
        }

        return delta;
    }

    /// <summary>Highest loot-pet auto-pickup radius in meters from <see cref="PetPickup"/> (10047) passives.</summary>
    public static float PetPickupRadius(IReadOnlyList<ActivePassive> passives)
    {
        if (passives is null || passives.Count == 0) return 0f;
        var best = 0f;
        foreach (var passive in passives)
        {
            if (passive.EffectType == PetPickup)
            {
                best = Math.Max(best, passive.Var(0));
            }
        }

        return best;
    }
}
