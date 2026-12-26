using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// What a hit brings its attacker: a share of its damage, flat amounts, and amounts taken from the target, never more than
/// the target has left.
/// </summary>
public readonly record struct HitRecovery(float HpRatio = 0f, float MpRatio = 0f, int Hp = 0, int Mp = 0, int HpSteal = 0,
    int MpSteal = 0)
{
    public HitRecovery With(HitRecovery other) => new(HpRatio + other.HpRatio, MpRatio + other.MpRatio, Hp + other.Hp,
        Mp + other.Mp, HpSteal + other.HpSteal, MpSteal + other.MpSteal);
}

/// <summary>
/// What the states change in the skills of one element, one nature and one intent (<c>SkillStateMod</c>). The
/// <paramref name="Casting"/> factor only holds for a skill whose own delay is at most <paramref name="CastingWithin"/> ticks.
/// </summary>
public readonly record struct SkillBoost(float Attack, float Magic, float Hate, float Cooldown, float ManaCost, float Casting,
    uint CastingWithin)
{
    public static readonly SkillBoost None = new(1f, 1f, 1f, 1f, 1f, 1f, 0);

    /// <summary><c>GetCastingMod</c>: the factor on the cast delay of a skill whose unmodified delay is <paramref name="delay"/>.</summary>
    public float CastingOf(uint delay) => delay <= CastingWithin ? Math.Max(0f, Casting) : 1f;
}

/// <summary>What the healed unit's own states do to a heal: <c>hp × ratio + flat</c>.</summary>
public readonly record struct HealReception(float HpRatio, float MpRatio, int Hp, int Mp);

/// <summary>
/// The active states that change a hit, a heal, a cost or the hate, as <c>StructCreature::applyState</c> registers them
/// (<c>CalculateStat.cpp:1997-2895</c>). Pure: the service rolls through <c>roll(n)</c>, a value in <c>[0, n)</c>.
/// </summary>
public static class StateCombatModifiers
{
    public const int AdditionalOnSkill = 24, AmpAdditionalOnSkill = 25;
    public const int AddHpOnAttack = 27;
    public const int AmpReceivedDamage = 30;
    public const int AddHpMpOnCritical = 34;
    public const int HealingAmplify = 35;
    public const int StealWithRegenStop = 40, Absorb = 41, Steal = 42;
    public const int ReducePercentByGroup = 46, ReduceValueByGroup = 47;
    public const int ForceChip = 71, SoulChip = 72, HealingChip = 73, LunarChip = 74;
    public const int IncreaseHate = 85, AmplifyHate = 86;
    public const int SkillInterruption = 87;
    public const int RegionState = 88;
    public const int ManaCostIncrease = 91;
    public const int RemoveGoodState = 97;
    public const int OnNormalAttack = 92, OnSkill = 93;
    public const int DetectInvisible = 111;
    public const int ChangingGroup = 115;
    public const int LendSkill = 203;
    public const int ResistHarmfulState = 2001;
    public const int AddAndReduceDamage = 3021;
    public const int ReducePercentAndValue = 3031;
    public const int DamageFromAttackPoint = 3062;
    public const int DotFromParameter = 3071;
    public const int Immortalize = 3111;

    /// <summary>States the official code knows by their code: the damage passed to the summon, the lightning congestion.</summary>
    public const int PassDamageState = 14012, LightningCongestion = 163420;

    /// <summary><c>CREATURE_ALL</c>, <c>CLASS_EVERY_WEAPON</c>, any element, any kind of skill.</summary>
    private const int Any = 99;

    /// <summary>A chip only counts for a quarter on a player or a summon.</summary>
    private const float ChipShareOnPlayers = 0.25f;

    /// <summary>
    /// <c>m_*StatePenalty</c> and the <c>DAMAGE_REDUCE</c> sums of <c>ProvideTargetInfo</c>: what the target's states do to
    /// the damage it takes. The reductions roll one by one and only answer the creature groups they name.
    /// </summary>
    public static HitModifiers Penalty(IReadOnlyList<ActiveStateRule> target, HitNature nature, bool ranged, int attackerGroup,
        bool targetIsPlayerOrSummon, Func<int, int> roll)
    {
        float ratio = 0f, reducedRatio = 0f, reducedValue = 0f;
        var chip = targetIsPlayerOrSummon ? ChipShareOnPlayers : 1f;
        foreach (var state in target)
        {
            switch (state.Rule.EffectType)
            {
                case AmpReceivedDamage:
                    ratio += nature switch
                    {
                        HitNature.PhysicalSkill => state.Scaled(5, 6),
                        HitNature.MagicalSkill => state.Scaled(9, 10),
                        HitNature.State => state.Scaled(3, 4),
                        _ => (int)state.Value(0) is Any || (int)state.Value(0) == (ranged ? 2 : 1) ? state.Scaled(7, 8) : 0f
                    };
                    break;
                case ForceChip:
                    ratio += chip * (nature switch
                    {
                        HitNature.Swing => state.Scaled(0, 1),
                        HitNature.PhysicalSkill => state.Scaled(2, 3),
                        _ => 0f
                    });
                    break;
                case SoulChip when nature == HitNature.MagicalSkill:
                    ratio += chip * state.Scaled(2, 3);
                    break;
                case LunarChip:
                    ratio += chip * (nature switch
                    {
                        HitNature.Swing => state.Scaled(0, 1),
                        HitNature.State => state.Scaled(12, 13),
                        _ => state.Scaled(2, 3)
                    });
                    break;
                case ReducePercentByGroup:
                    reducedRatio += Reduction(state, 0, (int)state.Value(6), 7, 11, nature, attackerGroup, roll);
                    break;
                case ReduceValueByGroup:
                    reducedValue += Reduction(state, 0, (int)state.Value(6), 7, 11, nature, attackerGroup, roll);
                    break;
                case AddAndReduceDamage:
                    reducedValue += Reduction(state, 9, (int)state.Scaled(15, 16), 17, 19, nature, attackerGroup, roll);
                    break;
                case ReducePercentAndValue:
                    reducedRatio += Reduction(state, 0, (int)state.Value(6), 7, 9, nature, attackerGroup, roll);
                    reducedValue += Reduction(state, 10, (int)state.Value(16), 17, 19, nature, attackerGroup, roll);
                    break;
            }
        }

        return new HitModifiers(StateFlat: -(int)reducedValue, StateRatio: ratio - reducedRatio);
    }

    /// <summary>One <c>DamageReduceInfo</c>: the pairs from <paramref name="first"/> are the swing, the physical skill, the magic.</summary>
    private static float Reduction(ActiveStateRule state, int first, int chance, int firstGroup, int lastGroup, HitNature nature,
        int attackerGroup, Func<int, int> roll)
    {
        if (nature == HitNature.State)
        {
            return 0f;
        }

        var applies = false;
        for (var i = firstGroup; i <= lastGroup && !applies; i++)
        {
            applies = (int)state.Value(i) is var group && (group == Any || group == attackerGroup);
        }

        return applies && chance > roll(100) ? state.Scaled(first + 2 * (int)nature, first + 2 * (int)nature + 1) : 0f;
    }

    /// <summary><c>EF_ADD_PARAMETER_ON_NORMAL_ATTACK</c>: the damage and critical of the bearer's swings, melee, ranged or both.</summary>
    public static HitModifiers SwingAdvantage(IReadOnlyList<ActiveStateRule> attacker, bool ranged, float critical)
    {
        var result = HitModifiers.None;
        foreach (var state in attacker)
        {
            if (AppliesToSwing(state, ranged))
            {
                result = result.With(new HitModifiers((int)(critical * (float)(state.Value(3) * state.Level))
                    + (int)(state.Value(4) * state.Level), AdvantageRatio: state.Scaled(0, 1)));
            }
        }

        return result;
    }

    /// <summary>What a swing's hate is multiplied by: <c>m_NormalStateAdvantage.fHate</c> or the ranged one.</summary>
    public static float SwingHate(IReadOnlyList<ActiveStateRule> attacker, bool ranged)
    {
        var ratio = 1f;
        foreach (var state in attacker)
        {
            if (AppliesToSwing(state, ranged))
            {
                ratio += (float)((ranged ? state.Value(5) : 0m) + state.Value(6) * state.Level);
            }
        }

        return ratio;
    }

    private static bool AppliesToSwing(ActiveStateRule state, bool ranged) => state.Rule.EffectType == OnNormalAttack
        && ((int)state.Value(9) == Any || (int)state.Value(9) == (ranged ? 1 : 0));

    /// <summary>
    /// <c>EF_ADD_PARAMETER_ON_SKILL</c> and <c>EF_MP_COST_INC</c>: what the caster's states do to a skill of this element,
    /// spell or physical act, harmful or not.
    /// </summary>
    public static SkillBoost OnCast(IReadOnlyList<ActiveStateRule> caster, bool spell, int element, bool harmful)
    {
        var boost = SkillBoost.None;
        foreach (var state in caster)
        {
            if (state.Rule.EffectType is not (OnSkill or ManaCostIncrease) || !Matches(state, 5, element))
            {
                continue;
            }

            if (state.Rule.EffectType == ManaCostIncrease)
            {
                if (Matches(state, 10, spell ? 2 : 1) && Matches(state, 11, harmful ? 1 : 0))
                {
                    boost = boost with { ManaCost = boost.ManaCost + state.Scaled(0, 1) };
                }
            }
            else if (Matches(state, 9, spell ? 2 : 1) && Matches(state, 10, harmful ? 1 : 0))
            {
                boost = boost with
                {
                    Attack = boost.Attack + state.Scaled(0, 1),
                    Magic = boost.Magic + state.Scaled(2, 3),
                    Hate = boost.Hate + (float)(state.Value(6) * state.Level),
                    Cooldown = boost.Cooldown + (float)(state.Value(7) * state.Level),
                    Casting = boost.Casting + (int)state.Scaled(12, 13),
                    CastingWithin = Math.Max(boost.CastingWithin, WithinOf(state))
                };
            }
        }

        return boost;
    }

    private static uint WithinOf(ActiveStateRule state) => (uint)Math.Max(0m, state.Value(11) * ServerClock.TicksPerSecond);

    /// <summary>
    /// The <c>EF_ADD_PARAMETER_ON_SKILL</c> states one use consumes (<c>value_8</c>). A state bound to a casting time
    /// (<c>value_11</c>) survives a skill whose own <paramref name="delay"/> is longer: it did nothing for it.
    /// </summary>
    public static IEnumerable<int> Exhausted(IReadOnlyList<ActiveStateRule> caster, bool spell, int element, bool harmful, uint delay)
    {
        foreach (var state in caster)
        {
            if (state.Rule.EffectType == OnSkill && state.Value(8) != 0m && Matches(state, 5, element)
                && Matches(state, 9, spell ? 2 : 1) && Matches(state, 10, harmful ? 1 : 0)
                && (state.Value(11) == 0m || WithinOf(state) >= delay))
            {
                yield return state.Rule.StateId;
            }
        }
    }

    private static bool Matches(ActiveStateRule state, int index, int wanted) =>
        (int)state.Value(index) is var value && (value == Any || value == wanted);

    /// <summary>
    /// The additional damages of a skill (<c>m_vPhysicalSkillAdditionalDamage</c>, <c>m_vMagicalSkillAdditionalDamage</c>):
    /// effects 24 and 25, whose <c>value_5</c> asks for an element of skill, and 3062.
    /// </summary>
    public static IReadOnlyList<AdditionalDamage> OnSkillHit(IReadOnlyList<ActiveStateRule> caster, bool magical, int element,
        ItemType? weapon, float attackPoint, float magicPoint)
    {
        List<AdditionalDamage> result = null;
        foreach (var state in caster)
        {
            switch (state.Rule.EffectType)
            {
                case AdditionalOnSkill or AmpAdditionalOnSkill when Matches(state, 11, magical ? 1 : 0) && Matches(state, 5, element):
                    var flat = state.Rule.EffectType == AdditionalOnSkill;
                    (result ??= new()).Add(new AdditionalDamage((int)state.Scaled(6, 7), AttackMechanics.Element(state.Value(8)),
                        flat ? (int)state.Scaled(0, 1) : 0f, flat ? 0f : state.Scaled(0, 1)));
                    break;
                case DamageFromAttackPoint when (int)state.Value(magical ? 13 : 12) == 1:
                    if (FromAttackPoint(state, weapon, attackPoint, magicPoint) is { } extra)
                    {
                        (result ??= new()).Add(extra);
                    }

                    break;
            }
        }

        return (IReadOnlyList<AdditionalDamage>)result ?? Array.Empty<AdditionalDamage>();
    }

    /// <summary>
    /// <c>EF_AMP_DAMAGE_BASED_ATTACK_POINT</c>: a share of the physical attack (<c>value_4</c> 0 or 99) and of the magical
    /// one (1 or 99), with the weapons of <c>value_14..17</c>.
    /// </summary>
    public static AdditionalDamage? FromAttackPoint(ActiveStateRule state, ItemType? weapon, float attackPoint, float magicPoint)
    {
        if ((int)state.Value(14) != Any && !AttackMechanics.MatchesWeapon(state, weapon, 14))
        {
            return null;
        }

        var from = (Matches(state, 4, 0) ? attackPoint : 0f) + (Matches(state, 4, 1) ? magicPoint : 0f);
        var amount = (int)(from * state.Scaled(0, 1));
        return amount <= 0 ? null : new AdditionalDamage((int)state.Scaled(5, 6), AttackMechanics.Element(state.Value(7)), amount, 0f);
    }

    /// <summary>The procs of a swing that landed (27, 40, 41, 42): each has its weapons and its own roll.</summary>
    public static HitRecovery OnSwingHit(IReadOnlyList<ActiveStateRule> attacker, ItemType? weapon, Func<int, int> roll)
    {
        var result = default(HitRecovery);
        foreach (var state in attacker)
        {
            if (state.Rule.EffectType is not (AddHpOnAttack or StealWithRegenStop or Absorb or Steal)
                || ((int)state.Value(8) != Any && !AttackMechanics.MatchesWeapon(state, weapon))
                || roll(100) >= (int)state.Scaled(6, 7))
            {
                continue;
            }

            float hp = state.Scaled(0, 1), mp = state.Scaled(2, 3);
            result = result.With(state.Rule.EffectType switch
            {
                Absorb => new HitRecovery(HpRatio: hp, MpRatio: mp),
                AddHpOnAttack => new HitRecovery(Hp: (int)hp, Mp: (int)mp),
                _ => new HitRecovery(HpSteal: (int)hp, MpSteal: (int)mp)
            });
        }

        return result;
    }

    /// <summary><c>ProcessAddHPMPOnCritical</c>: what a critical hit gives its author.</summary>
    public static HitRecovery OnCritical(IReadOnlyList<ActiveStateRule> attacker, Func<int, int> roll)
    {
        var result = default(HitRecovery);
        foreach (var state in attacker)
        {
            if (state.Rule.EffectType == AddHpMpOnCritical && roll(100) < (int)state.Scaled(4, 5))
            {
                result = result.With(new HitRecovery(Hp: (int)state.Scaled(0, 1), Mp: (int)state.Scaled(2, 3)));
            }
        }

        return result;
    }

    /// <summary>
    /// <c>StructCreature::Heal</c>/<c>MPHeal</c> on the healed unit: its own heal ratios (the passives' ones come in
    /// <paramref name="passives"/>) and its flat additions.
    /// </summary>
    public static HealReception Healed(IReadOnlyList<ActiveStateRule> healed, HealRatios passives)
    {
        var result = new HealReception(passives.Hp, passives.Mp, 0, 0);
        foreach (var state in healed)
        {
            if (state.Rule.EffectType == HealingAmplify)
            {
                result = new HealReception(result.HpRatio + state.Scaled(0, 1), result.MpRatio + state.Scaled(2, 3),
                    result.Hp + (int)state.Scaled(4, 5), result.Mp + (int)state.Scaled(6, 7));
            }
            else if (state.Rule.EffectType == HealingChip)
            {
                result = result with { HpRatio = result.HpRatio + state.Scaled(2, 3) };
            }
        }

        return result;
    }

    /// <summary>
    /// <c>GetHateMod</c>: <c>(hate + increase) × amplifier</c>, for the states that name this kind of act and its intent and
    /// the weapon in hand; a bare hand has none.
    /// </summary>
    public static int Hate(IReadOnlyList<ActiveStateRule> states, int hate, HateAct act, bool harmful, ItemType? weapon)
    {
        var amplifier = 1f;
        var increase = 0;
        foreach (var state in states)
        {
            if (state.Rule.EffectType is not (IncreaseHate or AmplifyHate) || weapon is null || !NamesWeapon(state, weapon.Value)
                || !Matches(state, 10, (int)act) || !Matches(state, 11, harmful ? 1 : 0))
            {
                continue;
            }

            if (state.Rule.EffectType == AmplifyHate)
            {
                amplifier += state.Scaled(0, 1);
            }
            else
            {
                increase += (int)state.Scaled(0, 1);
            }
        }

        return (int)((hate + increase) * amplifier);
    }

    private static bool NamesWeapon(ActiveStateRule state, ItemType weapon)
    {
        for (var i = 6; i <= 9; i++)
        {
            if (Matches(state, i, (int)weapon))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>EF_SKILL_INTERRUPTION</c>: the skills the bearer can no longer use, up to the first 0.</summary>
    public static bool IsInterrupted(IReadOnlyList<ActiveStateRule> states, int skillId)
    {
        foreach (var state in states)
        {
            for (var i = 0; state.Rule.EffectType == SkillInterruption && i < 12 && state.Value(i) != 0m; i++)
            {
                if ((int)state.Value(i) == skillId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <c>EF_ADD_SKILL</c>: five <c>(skill, level, level per state level)</c>, the levels the states add to a skill already
    /// known. The form naming a job with a negative code is left out: no state of the data uses it.
    /// </summary>
    public static int AddedSkillLevel(IReadOnlyList<ActiveStateRule> states, int skillId)
    {
        var added = 0;
        foreach (var state in states)
        {
            for (var i = 0; state.Rule.EffectType == LendSkill && i <= 12; i += 3)
            {
                if ((int)state.Value(i) == skillId)
                {
                    added += (int)state.Scaled(i + 1, i + 2);
                }
            }
        }

        return added;
    }

    /// <summary><c>EF_IMMORTALIZE</c>: the HP nothing takes the player under, the larger of a flat amount and a share.</summary>
    public static int MinimumHp(IReadOnlyList<ActiveStateRule> states, int maxHp)
    {
        decimal flat = 0m, share = 0m;
        foreach (var state in states)
        {
            if (state.Rule.EffectType == Immortalize)
            {
                flat = Math.Max(flat, state.Value(0));
                share = Math.Max(share, state.Value(1));
            }
        }

        return (int)Math.Max(flat, share * maxHp);
    }

    /// <summary>
    /// <c>EF_CHANGING_GROUP</c> (145230): the creature group the bearer passes for (<c>GetCreatureGroup</c>), 0 without one.
    /// </summary>
    public static int ChangedGroup(IReadOnlyList<ActiveStateRule> states)
    {
        var group = 0;
        foreach (var state in states)
        {
            if (state.Rule.EffectType == ChangingGroup)
            {
                group = (int)state.Value(0);
            }
        }

        return group;
    }

    /// <summary>
    /// <c>EF_RESIST_HARMFUL_STATE</c>: six <c>(state, base, per level)</c>, the chance in percent the bearer resists that
    /// state; the lightning congestion resists them all.
    /// </summary>
    public static float ResistChance(IReadOnlyList<ActiveStateRule> states, int stateId)
    {
        var chance = 0f;
        foreach (var state in states)
        {
            if (state.Rule.StateId == LightningCongestion)
            {
                chance += state.Scaled(4, 5);
            }

            for (var i = 0; state.Rule.EffectType == ResistHarmfulState && i <= 15; i += 3)
            {
                if ((int)state.Value(i) == stateId)
                {
                    chance += state.Scaled(i + 1, i + 2) * 100f;
                }
            }
        }

        return chance;
    }

    /// <summary>
    /// The passing on of the damage (14012): the share of the damage taken that goes to the main summon, never more than
    /// its HP.
    /// </summary>
    public static int PassedDamage(IReadOnlyList<ActiveStateRule> states, int damage, int summonHp)
    {
        foreach (var state in states)
        {
            if (state.Rule.StateId == PassDamageState)
            {
                return Math.Clamp((int)(damage * state.Scaled(0, 1)), 0, Math.Max(0, summonHp));
            }
        }

        return 0;
    }

    /// <summary>
    /// <c>EF_ADD_DAMAGE_OF_DOT_BASED_PARAMETER</c> (3071): what the caster's states add to the damage of its periodic
    /// states of this <paramref name="element"/>, two parts of <c>flat + share × damage</c>, both multiplied by the sum of
    /// the caster's parameters each part names.
    /// </summary>
    public static (float Flat, float Ratio) OnPeriodicDamage(IReadOnlyList<ActiveStateRule> caster, int element, StatBlock stats)
    {
        float flat = 0f, ratio = 0f;
        if (stats is null)
        {
            return (flat, ratio);
        }

        foreach (var state in caster)
        {
            for (var part = 0; state.Rule.EffectType == DotFromParameter && part < 2; part++)
            {
                var at = part * 6;
                if (!Matches(state, at, element))
                {
                    continue;
                }

                var sum = 0f;
                foreach (var target in ParameterBitset.Decode((uint)Math.Max(0m, state.Value(12 + 2 * part))))
                {
                    sum += stats.Get(target);
                }

                flat += state.Scaled(at + 1, at + 2) * sum;
                ratio += state.Scaled(at + 3, at + 4) * sum;
            }
        }

        return (flat, ratio);
    }
}

/// <summary>The <c>nHateModType</c> of <c>GetHateMod</c>.</summary>
public enum HateAct
{
    PhysicalSkill = 1,
    MagicalSkill = 2,
    Swing = 3
}
