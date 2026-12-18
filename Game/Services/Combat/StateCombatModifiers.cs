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

/// <summary>What the states change in the skills of one element, one nature and one intent (<c>SkillStateMod</c>).</summary>
public readonly record struct SkillBoost(float Attack = 1f, float Magic = 1f, int Critical = 0, float Hate = 1f,
    float Cooldown = 1f, float ManaCost = 1f)
{
    public static readonly SkillBoost None = new(1f, 1f, 0, 1f, 1f, 1f);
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
    public const int AreaStatePulse = RegionState;
    public const int ManaCostIncrease = 91;
    public const int OnNormalAttack = 92, OnSkill = 93;
    public const int PhysicalDamageBonus = OnNormalAttack, MagicalDamageBonus = OnSkill;
    public const int SilenceBlock = 110;
    public const int DetectInvisible = 111;
    public const int LendSkill = 203;
    public const int StateSkillLevel = LendSkill;
    public const int AddAndReduceDamage = 3021;
    public const int FlatDamageReduction = AddAndReduceDamage;
    public const int ReducePercentAndValue = 3031;
    public const int RatioDamageReduction = ReducePercentAndValue;
    public const int DamageFromAttackPoint = 3062;
    public const int AttackSpellBoost = DamageFromAttackPoint;
    public const int DotFromParameter = 3071;
    public const int Immortalize = 3111;
    public const int Immortality = Immortalize;
    public const int HealAmp = HealingAmplify;
    public const int HealChip = HealingChip;
    public const int LunaChip = LunarChip;
    public const int HateAmp = AmplifyHate;
    public const int SkillSeal = SkillInterruption;
    public const int VampiricDrain = StealWithRegenStop;
    public const int DamageAbsorb = Absorb;
    public const int MpOnHit = AddHpOnAttack;
    public const int RaceDamageReduction = ReducePercentByGroup;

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
                    Critical = boost.Critical + (int)(state.Value(4) * state.Level),
                    Hate = boost.Hate + (float)(state.Value(6) * state.Level),
                    Cooldown = boost.Cooldown + (float)(state.Value(7) * state.Level)
                };
            }
        }

        return boost;
    }

    /// <summary>The <c>EF_ADD_PARAMETER_ON_SKILL</c> states one use consumes (<c>value_8</c>).</summary>
    public static IEnumerable<int> Exhausted(IReadOnlyList<ActiveStateRule> caster, bool spell, int element, bool harmful)
    {
        foreach (var state in caster)
        {
            if (state.Rule.EffectType == OnSkill && state.Value(8) != 0m && Matches(state, 5, element)
                && Matches(state, 9, spell ? 2 : 1) && Matches(state, 10, harmful ? 1 : 0))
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

    /// <summary><c>EF_STEAL_WITH_REGEN_STOP</c>: the HP and the MP that no longer regenerate.</summary>
    public static (bool Hp, bool Mp) RegenStopped(IReadOnlyList<ActiveStateRule> states)
    {
        bool hp = false, mp = false;
        foreach (var state in states)
        {
            if (state.Rule.EffectType == StealWithRegenStop)
            {
                hp |= state.Value(12) != 0m;
                mp |= state.Value(13) != 0m;
            }
        }

        return (hp, mp);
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

    public static bool IsSkillBlocked(IReadOnlyList<ActiveStateRule> states, int skillId)
    {
        if (states is null || states.Count == 0) return false;
        if (IsInterrupted(states, skillId)) return true;
        foreach (var s in states)
        {
            if (s.Rule.EffectType == SkillInterruption && (int)s.Value(0) == 0) return true;
            if (s.Rule.EffectType == SilenceBlock) return true;
        }
        return false;
    }

    public static int BonusSkillLevel(IReadOnlyList<ActiveStateRule> states, int skillId) =>
        states is null || states.Count == 0 || skillId <= 0 ? 0 : AddedSkillLevel(states, skillId);

    public static (float Multiplier, float Flat) HealBonus(
        IReadOnlyList<ActiveStateRule> casterStates, IReadOnlyList<ActiveStateRule> targetStates)
    {
        var ratio = 0f;
        var flat = 0f;
        if (casterStates is not null)
        {
            foreach (var s in casterStates)
            {
                if (s.Rule.EffectType == HealingAmplify)
                {
                    ratio += s.Scaled(0, 1);
                    flat += s.Scaled(4, 5);
                }
            }
        }
        if (targetStates is not null)
        {
            foreach (var s in targetStates)
            {
                if (s.Rule.EffectType == HealingAmplify) ratio += s.Scaled(0, 1);
                else if (s.Rule.EffectType == HealingChip) ratio += s.Scaled(2, 3);
            }
        }
        return (Math.Max(0.1f, 1f + ratio), Math.Max(0f, flat));
    }

    public static float HateMultiplier(IReadOnlyList<ActiveStateRule> states)
    {
        if (states is null || states.Count == 0) return 1f;
        var bonus = 0f;
        foreach (var s in states)
        {
            if (s.Rule.EffectType == AmplifyHate) bonus += s.Scaled(0, 1);
        }
        return Math.Max(0f, 1f + bonus);
    }

    public static bool IsImmortal(IReadOnlyList<ActiveStateRule> states) =>
        states is not null && MinimumHp(states, 1) > 0;

    public static bool HasNoRegen(IReadOnlyList<ActiveStateRule> states) =>
        states is not null && RegenStopped(states) is (true, _) or (_, true);

    public static int DetectInvisibleLevel(IReadOnlyList<ActiveStateRule> states)
    {
        if (states is null || states.Count == 0) return 0;
        var best = 0;
        foreach (var s in states)
        {
            if (s.Rule.EffectType == DetectInvisible) best = Math.Max(best, (int)Math.Max(0f, s.Scaled(0, 1)));
        }
        return best;
    }

    public static (float Multiplier, float Flat) OutgoingDamage(
        IReadOnlyList<ActiveStateRule> states, DamageKind kind, Func<int, int> roll)
    {
        if (states is null || states.Count == 0) return (1f, 0f);
        var bonusRatio = 0f;
        var flat = 0f;
        foreach (var s in states)
        {
            switch (s.Rule.EffectType)
            {
                case AdditionalOnSkill:
                    var c = (int)s.Value(6);
                    if (c > 0 && c < 100 && roll(100) >= c) break;
                    var a = s.Scaled(0, 1);
                    if (a > 0f) { if (a <= 5f) bonusRatio += a * 0.05f; else flat += a; }
                    break;
                case OnNormalAttack when kind == DamageKind.Physical:
                    bonusRatio += s.Scaled(2, 3);
                    flat += (float)s.Value(7);
                    break;
                case OnSkill when kind == DamageKind.Magical:
                    bonusRatio += s.Scaled(2, 3);
                    break;
                case DamageFromAttackPoint:
                    var ch = (int)s.Value(5);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    bonusRatio += Math.Max(0f, s.Scaled(0, 1));
                    break;
            }
        }
        return (Math.Max(0.1f, 1f + bonusRatio), flat);
    }

    public static int ApplyIncomingDamage(int damage, IReadOnlyList<ActiveStateRule> defenderStates,
        DamageKind kind, int attackerRace, Func<int, int> roll)
    {
        if (damage <= 0 || defenderStates is null || defenderStates.Count == 0) return damage;
        var mult = 1f;
        var flatRed = 0f;
        var magical = kind == DamageKind.Magical;
        foreach (var s in defenderStates)
        {
            switch (s.Rule.EffectType)
            {
                case ReducePercentByGroup:
                {
                    var race = (int)s.Value(7);
                    if (race != 0 && race != Any && attackerRace != 0 && race != attackerRace) break;
                    var ch = (int)s.Value(6);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    var red = magical ? s.Scaled(2, 3) : s.Scaled(0, 1);
                    if (red > 0f) mult *= Math.Clamp(1f - red, 0.05f, 1f);
                    break;
                }
                case LunarChip:
                {
                    var amp = magical ? s.Scaled(2, 3) : s.Scaled(0, 1);
                    if (amp > 0f) mult *= 1f + amp;
                    break;
                }
                case AddAndReduceDamage:
                {
                    var ch = (int)s.Value(3);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    flatRed += Math.Max(0f, s.Scaled(0, 1));
                    var pct = (float)s.Value(magical ? 12 : 10);
                    if (pct > 0f) mult *= Math.Clamp(1f - pct / 100f, 0.05f, 1f);
                    break;
                }
                case ReducePercentAndValue:
                {
                    var ch = (int)s.Value(6);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    var red = magical ? s.Scaled(2, 3) : s.Scaled(0, 1);
                    if (red > 0f) mult *= Math.Clamp(1f - red, 0.05f, 1f);
                    break;
                }
                case DotFromParameter:
                {
                    var share = (float)s.Value(2);
                    if (share > 0f && share < 1f) mult *= 1f - share;
                    break;
                }
            }
        }
        return mult == 1f && flatRed == 0f ? damage : Math.Max(1, (int)(damage * mult - flatRed));
    }

    public static (int HpGain, int MpGain) OnHitRecovery(
        IReadOnlyList<ActiveStateRule> states, int damage, Func<int, int> roll)
    {
        if (damage <= 0 || states is null || states.Count == 0) return (0, 0);
        var hp = 0;
        var mp = 0;
        foreach (var s in states)
        {
            switch (s.Rule.EffectType)
            {
                case AddHpOnAttack:
                {
                    var ch = (int)s.Value(6);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    var amount = s.Scaled(2, 3);
                    mp += amount <= 1f ? (int)(damage * amount) : (int)amount;
                    break;
                }
                case AddHpMpOnCritical:
                {
                    var ch = (int)s.Value(4);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    hp += (int)Math.Max(0f, s.Scaled(0, 1));
                    break;
                }
                case StealWithRegenStop:
                {
                    var ch = (int)s.Scaled(6, 7);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    var h = s.Scaled(0, 1);
                    var m = s.Scaled(2, 3);
                    if (h > 0f) hp += h <= 1f ? (int)(damage * h) : (int)h;
                    if (m > 0f) mp += m <= 1f ? (int)(damage * m) : (int)m;
                    break;
                }
                case Absorb:
                {
                    var ch = (int)s.Value(6);
                    if (ch > 0 && ch < 100 && roll(100) >= ch) break;
                    var ratio = s.Scaled(0, 1) + s.Scaled(2, 3);
                    if (ratio > 0f) hp += (int)(damage * Math.Min(1f, ratio));
                    break;
                }
            }
        }
        return (hp, mp);
    }
}

/// <summary>The <c>nHateModType</c> of <c>GetHateMod</c>.</summary>
public enum HateAct
{
    PhysicalSkill = 1,
    MagicalSkill = 2,
    Swing = 3
}
