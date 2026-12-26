using System;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// The states a hit takes off its victim (<c>StructCreature::onDamage</c>): those whose time flags say so, sleep, the
/// nightmare, hiding, and by chance the ice, which breaks at <c>value_4 + value_5 × level</c>.
/// </summary>
public static class StateWaking
{
    public const int Sleep = 6005, Nightmare = 13601;
    public const int Frozen = 6009, TotalFrozen = 314113;

    public static bool Breaks(ActiveStateRule state, Func<int, int> roll)
    {
        if ((state.Rule.TimeType & StateTimeType.EraseOnDamaged) != 0 || Stealth.IsHidingState(state.Rule.StateId))
        {
            return true;
        }

        return state.Rule.StateId switch
        {
            Sleep or Nightmare => true,
            Frozen or TotalFrozen => roll(100) < (int)(state.Scaled(4, 5) * 100f),
            _ => false
        };
    }
}
