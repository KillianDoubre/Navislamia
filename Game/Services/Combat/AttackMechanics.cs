using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Casting;

namespace Navislamia.Game.Services.Combat;

/// <summary>An active state as the attack reads it: its rule (effect type and values) and its level.</summary>
public readonly record struct ActiveStateRule(StateRule Rule, int Level)
{
    public decimal Value(int index) =>
        Rule.Values is not null && index < Rule.Values.Length ? Rule.Values[index] : 0m;

    /// <summary><c>value_a + level × value_b</c>, the shape every combat state uses.</summary>
    public float Scaled(int a, int b) => (float)(Value(a) + Level * Value(b));
}

/// <summary>The actions a state takes away (<c>STATUS_MOVABLE</c> … <c>STATUS_ITEM_USABLE</c>).</summary>
[System.Flags]
public enum ActionBlock
{
    None = 0,
    Move = 1,
    Attack = 2,
    Skill = 4,
    Magic = 8,
    Item = 16,
    Everything = Move | Attack | Skill | Magic | Item
}

/// <summary>Extra damage a state adds to a hit: a flat amount or a share of the hit, of one element.</summary>
public readonly record struct AdditionalDamage(int Ratio, int Element, float Flat, float Percent);

/// <summary>A state sending part of the damage back to an attacker within <paramref name="Range"/>.</summary>
public readonly record struct DamageReflect(int Ratio, int Element, float Flat, float PhysicalRatio, float MagicalRatio,
    float Range, bool IgnoresDefence);

/// <summary>
/// The official combat mechanics of a hit, pure: double attack, dual wield, bow, additional damage, mana
/// shield and reflection, from <c>StructCreature::Attack</c> (2012-11 <c>0x1400a18d0</c>) and the state
/// effects NGemity ports from the same table (<c>Unit::applyStateEffect</c>, <c>Unit::Attack</c>,
/// <c>Unit::DealDamage</c>).
/// </summary>
public static class AttackMechanics
{
    public const int DoubleAttackEffect = 21;
    public const int AdditionalDamageOnAttack = 22;
    public const int AmpAdditionalDamageOnAttack = 23;
    public const int DamageReflectPercent = 43;
    public const int DamageReflect = 44;
    public const int ManaShield = 49;

    /// <summary><c>CLASS_EVERY_WEAPON</c>: the state applies whatever the weapon.</summary>
    public const int EveryWeapon = 99;

    /// <summary>The number of elements of <c>ATTACK_INFO.elemental_damage</c>.</summary>
    public const int Elements = 7;

    /// <summary><c>ATTACK_EVENT__ATTACK_FLAG</c>.</summary>
    public const byte FlagUsingBow = 1, FlagUsingCrossBow = 2, FlagDoubleWeapon = 4, FlagDoubleAttack = 8;

    /// <summary><c>ATTACK_EVENT__ATTACK_ACTION</c> of the aiming half of a bow shot.</summary>
    public const byte ActionAiming = 2;

    /// <summary>The share of the attack interval a bow spends aiming; the shot takes the rest.</summary>
    public const float AimShare = 0.8f;

    /// <summary>
    /// The three parts of a bow's turn (<c>GetBowAttackInterval</c>, <c>GetBowInterval</c>): the weapon's
    /// <paramref name="rest"/> share is taken off the interval first, what is left is aimed for 0.8 and shot for 0.2, and
    /// the pause follows the shot. The whole turn lasts the ordinary interval.
    /// </summary>
    public static (uint Aim, uint Shot, uint Pause) BowTurn(uint intervalTicks, float rest)
    {
        var working = (uint)(intervalTicks * (1f - rest));
        return ((uint)(working * AimShare), (uint)(working * (1f - AimShare)), (uint)(intervalTicks * rest));
    }

    public static bool IsBow(ItemType? weapon) => weapon is ItemType.HeavyBow or ItemType.LightBow;

    public static bool IsCrossbow(ItemType? weapon) => weapon == ItemType.Crossbow;

    public static bool IsRanged(ItemType? weapon) => IsBow(weapon) || IsCrossbow(weapon);

    /// <summary>
    /// The arrow reserve a bow or crossbow shoots, <c>GetBulletCount()</c> of <c>onAttackRequest</c>: the shield
    /// slot's left hand, and only when it holds no weapon of its own (<see cref="LeftHandItem.WeaponType"/> unset
    /// for the <c>Bullet</c> group).
    /// </summary>
    public static bool HasArrows(LeftHandItem left) => left is { WeaponType: null } arrows && arrows.Amount >= 1;

    /// <summary>
    /// What an active state forbids (<c>CalculateStat.cpp:2679-2730, 2905-2978</c>, the <c>STATUS_MOVABLE</c>…
    /// <c>STATUS_ITEM_USABLE</c> flags): <c>EF_MISC</c> by its code, <c>EF_MEZZ</c> (82) and <c>EF_TRANSFORMATION</c>
    /// (104) by their values. Fear forbids everything: it clears <c>IsActable</c>.
    /// </summary>
    public static ActionBlock Blocks(int stateId, int effectType, IReadOnlyList<decimal> values)
    {
        decimal Value(int i) => values is not null && i < values.Count ? values[i] : 0m;
        ActionBlock When(int i, ActionBlock block) => Value(i) != 0m ? block : ActionBlock.None;
        return effectType switch
        {
            0 => stateId switch
            {
                // Nightmare, stun, sleep, seal, shine wall, carelessness, fall from a mount, both stone curses, both
                // frozen, fear.
                13601 or 6006 or 6005 or 999990 or 999991 or 9007 or 9001 or 6012 or 6019 or 6009 or 314113 or 6008
                    => ActionBlock.Everything,
                // Hold, earth restriction, frozen snare.
                6007 or 13023 or 13003 => ActionBlock.Move,
                // Mute.
                6013 => ActionBlock.Magic,
                // The protecting force of the beginning, hide, the trace of the fugitive.
                201085 or 6016 or 201084 => ActionBlock.Attack,
                // Squall of arrows.
                12678 => When(1, ActionBlock.Move),
                _ => ActionBlock.None
            },
            82 => When(0, ActionBlock.Everything) | When(1, ActionBlock.Move) | When(2, ActionBlock.Attack)
                  | When(3, ActionBlock.Skill) | When(4, ActionBlock.Magic),
            104 => When(1, ActionBlock.Move) | When(2, ActionBlock.Attack)
                   | (Value(3) switch
                   {
                       1m => ActionBlock.Skill,
                       2m => ActionBlock.Magic,
                       3m => ActionBlock.Skill | ActionBlock.Magic,
                       _ => ActionBlock.None
                   }) | When(5, ActionBlock.Item),
            // A changed form says itself whether its bearer still casts.
            114 => Value(2) == 0m ? ActionBlock.Skill | ActionBlock.Magic : ActionBlock.None,
            _ => ActionBlock.None
        };
    }

    /// <summary>
    /// Whether an active state puts its bearer out of the reach of any hit (<c>STATUS_MORTAL</c> off): the stone curse, the
    /// protecting force of the beginning, and the control states and transformations that say so.
    /// </summary>
    public static bool Untouchable(int stateId, int effectType, IReadOnlyList<decimal> values)
    {
        bool Says(int i) => values is not null && i < values.Count && values[i] != 0m;
        return effectType switch
        {
            0 => stateId is 6012 or 201085,
            82 => Says(5),
            104 => Says(4),
            _ => false
        };
    }

    /// <summary>
    /// Two weapons are in use when the shield slot holds a weapon and the main hand is not a bow (the shield slot
    /// of an archer holds the arrows).
    /// </summary>
    public static bool IsDualWield(ItemType? right, ItemType? left) => left is not null && right is not null && !IsRanged(right);

    /// <summary>
    /// The weapon filter of a state: four values from <paramref name="first"/>, 99 meaning any weapon, no weapon none.
    /// </summary>
    public static bool MatchesWeapon(ActiveStateRule state, ItemType? weapon, int first = 8)
    {
        if (weapon is null)
        {
            return false;
        }

        if ((int)state.Value(first) == EveryWeapon)
        {
            return true;
        }

        for (var i = first; i < first + 4; i++)
        {
            if ((int)state.Value(i) == (int)weapon.Value)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>SEF_DOUBLE_ATTACK</c>: the chance out of 100 of doubling the hits, <c>value_0 + level × value_1</c>.</summary>
    public static float DoubleAttackRatio(IEnumerable<ActiveStateRule> states, ItemType? weapon)
    {
        var ratio = 0f;
        foreach (var state in states)
        {
            if (state.Rule.EffectType == DoubleAttackEffect && MatchesWeapon(state, weapon))
            {
                ratio += state.Scaled(0, 1);
            }
        }

        return ratio;
    }

    /// <summary>
    /// The number of hits of a swing: 2 with two weapons, doubled again when the double attack roll
    /// (<c>irand(1, 100) &lt; ratio</c>) succeeds.
    /// </summary>
    public static int HitCount(bool dualWield, bool doubleAttack) => (dualWield ? 2 : 1) * (doubleAttack ? 2 : 1);

    /// <summary>
    /// The additional damages of a swing: <c>SEF_ADDITIONAL_DAMAGE_ON_ATTACK</c> (flat) and
    /// <c>SEF_AMP_ADDITIONAL_DAMAGE_ON_ATTACK</c> (share of the hit), <c>value_11</c> 0 for melee, 1 for ranged, 99 for both,
    /// chance <c>value_6 + level × value_7</c>, element <c>value_8</c>, amount <c>value_0 + level × value_1</c>;
    /// <c>EF_ADD_REDUCE_DAMAGE_ON_ATTACK</c> (3021), its own layout of the same; and the share of the attack of 3062.
    /// </summary>
    public static IReadOnlyList<AdditionalDamage> AdditionalDamages(IEnumerable<ActiveStateRule> states, bool ranged,
        ItemType? weapon = null, float attackPoint = 0f, float magicPoint = 0f)
    {
        List<AdditionalDamage> result = null;
        foreach (var state in states)
        {
            switch (state.Rule.EffectType)
            {
                case AdditionalDamageOnAttack when ForSwing(state, 11, ranged):
                    Add(new AdditionalDamage((int)state.Scaled(6, 7), Element(state.Value(8)), (int)state.Scaled(0, 1), 0f));
                    break;
                case AmpAdditionalDamageOnAttack when ForSwing(state, 11, ranged):
                    Add(new AdditionalDamage((int)state.Scaled(6, 7), Element(state.Value(8)), 0f, state.Scaled(0, 1)));
                    break;
                case StateCombatModifiers.AddAndReduceDamage when ForSwing(state, 7, ranged):
                    Add(new AdditionalDamage((int)state.Scaled(3, 4), Element(state.Value(5)), (int)state.Scaled(0, 1), 0f));
                    break;
                case StateCombatModifiers.DamageFromAttackPoint when (int)state.Value(ranged ? 11 : 10) == 1
                    && StateCombatModifiers.FromAttackPoint(state, weapon, attackPoint, magicPoint) is { } extra:
                    Add(extra);
                    break;
            }
        }

        return (IReadOnlyList<AdditionalDamage>)result ?? Array.Empty<AdditionalDamage>();

        void Add(AdditionalDamage damage) => (result ??= new List<AdditionalDamage>()).Add(damage);
    }

    private static bool ForSwing(ActiveStateRule state, int index, bool ranged) =>
        (int)state.Value(index) is var applies && (applies == EveryWeapon || applies == (ranged ? 1 : 0));

    /// <summary>An element as a slot of <c>elemental_damage</c>.</summary>
    internal static int Element(decimal value) => Math.Clamp((int)value, 0, Elements - 1);

    /// <summary>What an additional damage adds to a hit of <paramref name="hitDamage"/>, when its roll succeeds.</summary>
    public static int AdditionalAmount(AdditionalDamage extra, int hitDamage) =>
        extra.Flat != 0f ? (int)extra.Flat : (int)(extra.Percent * hitDamage);

    /// <summary>
    /// <c>SEF_MANA_SHIELD</c>: the share of a hit the MP absorb, <c>value_0 + level × value_1</c>, for physical hits
    /// (<c>value_4</c> 1 or 99) or magical ones (2 or 99), clamped to [0, 1].
    /// </summary>
    public static float ManaShieldRatio(IEnumerable<ActiveStateRule> states, bool magical)
    {
        var ratio = 0f;
        foreach (var state in states)
        {
            if (state.Rule.EffectType != ManaShield)
            {
                continue;
            }

            var target = (int)state.Value(4);
            if (target == 99 || target == (magical ? 2 : 1))
            {
                ratio += state.Scaled(0, 1);
            }
        }

        return Math.Clamp(ratio, 0f, 1f);
    }

    /// <summary>The MP a mana shield takes for a hit, never more than the MP left (<c>Unit::DealDamage</c>).</summary>
    public static int ManaShieldAbsorb(int damage, float ratio, int mp) => Math.Max(0, Math.Min((int)(damage * ratio), mp));

    /// <summary>
    /// <c>EF_DAMAGE_REFLECT_PERCENT</c> (shares of the swings <c>value_0/1</c>, of the physical spells <c>value_2/3</c>, always
    /// the same in the data, and of the magical ones <c>value_4/5</c>; range <c>value_9</c>, defence ignored by
    /// <c>value_10</c>) and <c>EF_DAMAGE_REFLECT</c> (a flat <c>value_0 + level × value_1</c>, within <c>REFLECT_RANGE</c>);
    /// chance <c>value_6 + level × value_7</c>, element <c>value_8</c>.
    /// </summary>
    public static IReadOnlyList<DamageReflect> Reflects(IEnumerable<ActiveStateRule> states)
    {
        List<DamageReflect> result = null;
        foreach (var state in states)
        {
            var element = Math.Clamp((int)state.Value(8), 0, Elements - 1);
            if (state.Rule.EffectType == DamageReflectPercent)
            {
                (result ??= new List<DamageReflect>()).Add(new DamageReflect((int)state.Scaled(6, 7), element, 0f,
                    state.Scaled(0, 1), state.Scaled(4, 5), (float)state.Value(9) * CombatRange.PlayerUnitSize, state.Value(10) != 0m));
            }
            else if (state.Rule.EffectType == DamageReflect)
            {
                (result ??= new List<DamageReflect>()).Add(new DamageReflect((int)state.Scaled(6, 7), element,
                    state.Scaled(0, 1), 0f, 0f, 4 * CombatRange.PlayerUnitSize, state.Value(9) != 0m));
            }
        }

        return (IReadOnlyList<DamageReflect>)result ?? Array.Empty<DamageReflect>();
    }

    /// <summary>What a reflection sends back for a hit of <paramref name="damage"/>.</summary>
    public static int ReflectAmount(DamageReflect reflect, int damage, bool magical) =>
        reflect.Flat != 0f ? (int)reflect.Flat : (int)(damage * (magical ? reflect.MagicalRatio : reflect.PhysicalRatio));

    /// <summary>The <c>attack_flag</c> of a swing, last one wins as in <c>broadcastAttackMessage</c>.</summary>
    public static byte AttackFlag(bool doubleAttack, bool dualWield, ItemType? weapon)
    {
        byte flag = 0;
        if (doubleAttack) flag = FlagDoubleAttack;
        if (dualWield) flag = FlagDoubleWeapon;
        if (IsBow(weapon)) flag = FlagUsingBow;
        if (IsCrossbow(weapon)) flag = FlagUsingCrossBow;
        return flag;
    }
}
