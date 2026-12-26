using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.Services.Stats;

/// <summary>What a passive's conditions read of its owner: the main-hand weapon, a shield, the class of the armour.</summary>
/// <param name="Armored">Whether the armour slot is filled, whatever its class.</param>
public readonly record struct PassiveWearer(ItemType? Weapon, bool Shield, ItemType? Armor, bool Armored = false);

/// <summary>The share of a worn item's own attack and defence a creature gets (<c>EF_SUMMON_ITEM_EXPERT</c>, 10046).</summary>
public readonly record struct CreatureItemRatios(float Attack, float Magic, float Defence, float MagicDefence)
{
    public float Of(StatTarget target) => target switch
    {
        StatTarget.AttackPointRight => Attack,
        StatTarget.MagicPoint => Magic,
        StatTarget.Defence => Defence,
        StatTarget.MagicDefence => MagicDefence,
        _ => 1f
    };
}

/// <summary>
/// A learned passive that is a rule rather than a stat (a cost, a damage, a resistance to a state…): its row and its
/// level, read by the code that applies the rule.
/// </summary>
public sealed record ActivePassive(int SkillId, int EffectType, IReadOnlyList<decimal> Vars, int Level)
{
    public float Var(int index) => index < Vars.Count ? (float)Vars[index] : 0f;

    /// <summary><c>var[index] + var[index + 1] × level</c>, the official <c>(base, per level)</c> pair.</summary>
    public float PerLevel(int index) => Var(index) + Var(index + 1) * Level;
}
