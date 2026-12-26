using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// Hiding (<c>STATUS_HIDING</c>): the states Hide (6016) and Trace of a fugitive (201084) take their bearer out of the sight
/// of anybody farther than what its own states detect (<c>EF_DETECT_HIDE</c>). A monster detects nothing.
/// </summary>
public static class Stealth
{
    public const int Hide = 6016, TraceOfFugitive = 201084;

    /// <summary><c>GameRule::DEFAULT_UNIT_SIZE</c>: the units of a metre.</summary>
    private const float UnitsPerMetre = 12f;

    public static bool IsHidingState(int stateId) => stateId is Hide or TraceOfFugitive;

    public static bool IsHidden(IReadOnlyList<ActiveStateRule> states)
    {
        foreach (var state in states)
        {
            if (IsHidingState(state.Rule.StateId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>m_fDetectHideRange</c>, in world units.</summary>
    public static float DetectRange(IReadOnlyList<ActiveStateRule> observer)
    {
        var metres = 0f;
        foreach (var state in observer)
        {
            if (state.Rule.EffectType == StateCombatModifiers.DetectInvisible)
            {
                metres += state.Scaled(0, 1);
            }
        }

        return Math.Max(0f, metres * UnitsPerMetre);
    }

    /// <summary><c>IsVisible</c>: a hidden target is only seen within the range the observer detects.</summary>
    public static bool IsSeen(bool hidden, float detectRange, float distance) =>
        !hidden || (detectRange > 0f && distance <= detectRange);
}
