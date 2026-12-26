using System;
using System.Collections.Generic;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// The states that weaken other states (state effect 84): <c>value_0 + value_1 × level</c> levels taken off each state they
/// name in <c>value_2..value_10</c>. A state left without a level keeps its icon and does nothing at all
/// (<c>StructCreature::CalculateStat</c>).
/// </summary>
public static class StateDampening
{
    public const int LowerStateLevel = 84;

    private const int FirstState = 2, LastState = 10;

    /// <summary>The states as they act: with the levels they are left with, without those that have none.</summary>
    public static IReadOnlyList<ActiveBuff> Effective(this IStateCatalog catalog, IReadOnlyList<ActiveBuff> states)
    {
        var levels = Taken(catalog, states);
        if (levels is null)
        {
            return states;
        }

        var result = new List<ActiveBuff>(states.Count);
        foreach (var state in states)
        {
            var left = state.StateLevel;
            if (levels.TryGetValue(state.StateId, out var taken) && taken > 0)
            {
                // What one instance does not absorb goes to the next one of the same state.
                left -= Math.Min(taken, state.StateLevel);
                levels[state.StateId] = taken - (state.StateLevel - left);
            }

            if (left > 0)
            {
                result.Add(left == state.StateLevel ? state : state with { StateLevel = left });
            }
        }

        return result;
    }

    private static Dictionary<int, int> Taken(IStateCatalog catalog, IReadOnlyList<ActiveBuff> states)
    {
        Dictionary<int, int> levels = null;
        foreach (var state in states)
        {
            var rule = catalog.GetRule(state.StateId);
            if (rule.EffectType != LowerStateLevel)
            {
                continue;
            }

            var active = new ActiveStateRule(rule, state.StateLevel);
            var amount = (int)active.Scaled(0, 1);
            for (var i = FirstState; i <= LastState; i++)
            {
                if ((int)active.Value(i) is var named and not 0)
                {
                    levels ??= new Dictionary<int, int>();
                    levels[named] = levels.GetValueOrDefault(named) + amount;
                }
            }
        }

        return levels;
    }
}
