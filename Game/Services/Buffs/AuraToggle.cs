using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Buffs;

public enum AuraAction
{
    /// <summary>Nothing was active in the group: switch this aura on.</summary>
    TurnOn,

    /// <summary>This exact aura was active: casting it again switches it off.</summary>
    TurnOff,

    /// <summary>Another aura of the same group was active: switch it off and this one on.</summary>
    Swap
}

/// <summary>
/// The aura toggle rule, <c>StructCreature::TurnOnAura</c>: one aura per <c>toggle_group</c> is active at a time. Recasting
/// the same aura turns it off; casting a different aura of the same group swaps it. Group 0 is no group: its auras add up.
/// </summary>
public static class AuraToggle
{
    /// <summary><c>TOGGLE_REFRESH_TIME</c>: how often a lit aura takes its mana.</summary>
    public const int RefreshTicks = 500;

    private const int Differential = 702;

    /// <summary>The key an aura is held under: its group, or itself when it belongs to none.</summary>
    public static int Group(CastableBuffFields fields) => fields.ToggleGroup != 0 ? fields.ToggleGroup : -fields.SkillId;

    /// <summary><c>var0 + var1 × level</c> of mana, the enhance term already folded in.</summary>
    public static decimal Upkeep(CastableBuffFields fields, int level) => Var(fields, 0) + Var(fields, 1) * level;

    /// <summary>
    /// The states an aura puts: its own and the two of <c>var3</c>/<c>var4</c>. The differential one (702) puts those on the
    /// master and <c>var5</c> to <c>var7</c> on the creature.
    /// </summary>
    public static IEnumerable<int> States(CastableBuffFields fields, bool onSummon)
    {
        var states = fields.EffectType == Differential && onSummon
            ? new[] { (int)Var(fields, 5), (int)Var(fields, 6), (int)Var(fields, 7) }
            : new[] { fields.StateId, (int)Var(fields, 3), (int)Var(fields, 4) };
        return states.Where(state => state > 0);
    }

    private static decimal Var(CastableBuffFields fields, int index) =>
        fields.Vars is { } vars && index < vars.Length ? vars[index] : 0m;

    /// <param name="activeSkillId">The aura currently active in the requested skill's toggle group, or 0.</param>
    public static AuraAction Resolve(int activeSkillId, int requestedSkillId)
    {
        if (activeSkillId == 0)
        {
            return AuraAction.TurnOn;
        }

        return activeSkillId == requestedSkillId ? AuraAction.TurnOff : AuraAction.Swap;
    }
}
