using System.Collections.Generic;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// What the active states of a unit keep it from doing, the same way for a player, a creature and a monster
/// (<c>StructCreature::IsActable</c>, <c>IsMovable</c>, <c>IsAttackable</c>, <c>IsSkillCastable</c>, <c>IsMagicCastable</c>).
/// </summary>
public static class Restraint
{
    /// <summary><c>StructState::FEAR</c>: its bearer runs in every direction until it ends.</summary>
    public const int FearState = 6008;

    /// <summary>The length of one leg of a flight.</summary>
    public const float FlightDistance = 120f;

    private const uint NeverExpires = uint.MaxValue;

    public static ActionBlock Of(IStateCatalog catalog, IReadOnlyList<ActiveBuff> states, uint now)
    {
        var blocked = ActionBlock.None;
        if (catalog is null || states is null || states.Count == 0) return blocked;
        foreach (var state in catalog.Effective(states))
        {
            if (!IsActive(state, now)) continue;
            var rule = catalog.GetRule(state.StateId);
            blocked |= AttackMechanics.Blocks(state.StateId, rule.EffectType, rule.Values);
        }

        return blocked;
    }

    /// <summary>The fear the unit is under, with the move speed it adds (<c>value_1</c>); false without one.</summary>
    public static bool TryGetFear(IStateCatalog catalog, IReadOnlyList<ActiveBuff> states, uint now, out ActiveBuff fear,
        out float extraSpeed)
    {
        fear = default;
        extraSpeed = 0f;
        if (catalog is null || states is null) return false;
        foreach (var state in states)
        {
            if (state.StateId != FearState || !IsActive(state, now)) continue;
            fear = state;
            var values = catalog.GetRule(FearState).Values;
            extraSpeed = values is { Length: > 1 } ? (float)values[1] : 0f;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The end of a leg of a flight: straight away from (<paramref name="fromX"/>, <paramref name="fromY"/>) when the leg is
    /// the first, <paramref name="angle"/> otherwise. The official server runs its first leg <em>toward</em> the caster, a
    /// sign it got wrong.
    /// </summary>
    public static (float X, float Y) FlightEnd(float x, float y, (float X, float Y)? from, double angle)
    {
        if (from is { } source)
        {
            var distance = CombatRange.Distance(x, y, source.X, source.Y);
            if (distance > 0.001f)
            {
                return (x + (x - source.X) * FlightDistance / distance, y + (y - source.Y) * FlightDistance / distance);
            }
        }

        return (x + (float)System.Math.Sin(angle) * FlightDistance, y + (float)System.Math.Cos(angle) * FlightDistance);
    }

    /// <summary>An expired state the tick has not removed yet holds nobody.</summary>
    private static bool IsActive(ActiveBuff state, uint now) =>
        state.EndTick == NeverExpires || unchecked((int)(now - state.EndTick)) <= 0;
}
