using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// Two weapons of the same one-handed class and the skills that allow them: what <c>GetWeaponClass</c>,
/// <c>applyDoubleWeaponEffect</c> and <c>StructPlayer::TranslateWearPosition</c> ask of both hands.
/// </summary>
public static class DualWield
{
    /// <summary><c>SKILL_DUAL_SWORD_EXPERT</c>, <c>SKILL_TWIN_BLADE_EXPERT</c> and <c>SKILL_TWIN_AXE_EXPERT</c>.</summary>
    public const int DualSwordExpert = 1181, TwinBladeExpert = 61010, TwinAxeExpert = 61015;

    /// <summary>The class both hands make together, or the main hand's own.</summary>
    public static ItemType? ClassOf(ItemType? right, ItemType? left) => right != left
        ? right
        : right switch
        {
            ItemType.OnehandSword => ItemType.DoubleSword,
            ItemType.Dagger => ItemType.DoubleDagger,
            ItemType.OnehandAxe => ItemType.DoubleAxe,
            _ => right
        };

    /// <summary>The one-handed class of each hand behind a double class, any other class unchanged.</summary>
    public static ItemType? HandOf(ItemType? weapon) => weapon switch
    {
        ItemType.DoubleSword => ItemType.OnehandSword,
        ItemType.DoubleDagger => ItemType.Dagger,
        ItemType.DoubleAxe => ItemType.OnehandAxe,
        _ => weapon
    };

    /// <summary>The level of the skill that allows two weapons of this class, 0 when it is not known.</summary>
    public static int ExpertLevel(ItemType weapon, Func<int, int> skillLevel) => weapon switch
    {
        ItemType.OnehandSword or ItemType.DoubleSword => skillLevel(DualSwordExpert) is var sword and > 0
            ? sword : skillLevel(TwinBladeExpert),
        ItemType.Dagger or ItemType.DoubleDagger => skillLevel(TwinBladeExpert),
        ItemType.OnehandAxe or ItemType.DoubleAxe => skillLevel(TwinAxeExpert),
        _ => 0
    };

    /// <summary><c>m_nDoubleWeaponMasteryLevel</c>: 1 at least with a weapon in each hand, 0 otherwise.</summary>
    public static int Mastery(ItemType? right, ItemType? left, Func<int, int> skillLevel) =>
        AttackMechanics.IsDualWield(right, left) ? Math.Max(1, ExpertLevel(right!.Value, skillLevel)) : 0;

    /// <summary>
    /// The slot of a weapon put on the left hand: that hand for the twin of the right one once the skill is learned, the
    /// right hand otherwise, and none (null) while the right hand is empty.
    /// </summary>
    public static ItemWearType? SlotOfLeftWeapon(ItemType weapon, ItemType? right, Func<int, int> skillLevel)
    {
        if (right is not { } main)
        {
            return null;
        }

        return main == weapon && ClassOf(main, weapon) != main && ExpertLevel(main, skillLevel) > 0
            ? ItemWearType.Shield : ItemWearType.Weapon;
    }

    /// <summary>A level lookup over the learned skills.</summary>
    public static Func<int, int> Levels(IReadOnlyDictionary<int, byte> skills) =>
        id => skills is not null && skills.TryGetValue(id, out var level) ? level : 0;
}
