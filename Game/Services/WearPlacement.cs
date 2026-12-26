using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Combat;

namespace Navislamia.Game.Services;

/// <summary>What a wear slot already holds, as the placement of another item needs it.</summary>
public readonly record struct WornPiece(ItemWearType WearType, ItemType Class)
{
    public bool IsTwoHanded => WearType == ItemWearType.Twohand;

    public bool IsWeapon => WearType is ItemWearType.Weapon or ItemWearType.Twohand;

    /// <summary>Arrows and bolts share the left hand with the shields and carry no class.</summary>
    public bool IsBullet => WearType == ItemWearType.Shield && Class != ItemType.Shield;

    public bool IsRanged => IsWeapon && AttackMechanics.IsRanged(Class);
}

/// <summary>
/// Where an item goes when the client asks for a slot, and what it takes off on the way
/// (<c>StructPlayer::TranslateWearPosition</c>). The original server never compared the requested slot with the item's
/// own, so a forged request wore a weapon in each of the 24 slots and added up their stats: here an item only goes to
/// the slots its resource declares.
/// </summary>
public static class WearPlacement
{
    /// <summary>
    /// The slot <paramref name="item"/> takes for a request naming <paramref name="requested"/>, or false when it has no
    /// place there. <paramref name="cleared"/> lists the slots to empty first, the taken one included.
    /// </summary>
    public static bool TryPlace(WornPiece item, ItemWearType requested, Func<ItemWearType, WornPiece?> at,
        Func<int, int> skillLevel, out ItemWearType slot, out IReadOnlyList<ItemWearType> cleared)
    {
        cleared = Array.Empty<ItemWearType>();
        if (Resolve(item, requested, at, skillLevel) is not { } place)
        {
            slot = ItemWearType.None;
            return false;
        }

        slot = place;
        var off = new List<ItemWearType>();
        if (at(slot) is not null)
        {
            TakeOff(slot, at, off);
        }

        if (slot == ItemWearType.Weapon && item.IsTwoHanded && at(ItemWearType.Shield) is { } other
            && !(item.IsRanged && other.IsBullet))
        {
            TakeOff(ItemWearType.Shield, at, off);
        }

        if (slot == ItemWearType.Shield)
        {
            if (at(ItemWearType.Weapon) is { IsTwoHanded: true } main && !(main.IsRanged && item.IsBullet))
            {
                TakeOff(ItemWearType.Weapon, at, off);
            }

            if (at(ItemWearType.DecoShield) is not null)
            {
                TakeOff(ItemWearType.DecoShield, at, off);
            }
        }

        if (item.WearType == ItemWearType.TwofingerRing && at(ItemWearType.SecondRing) is not null)
        {
            TakeOff(ItemWearType.SecondRing, at, off);
        }

        if (slot == ItemWearType.SecondRing && at(ItemWearType.Ring) is { WearType: ItemWearType.TwofingerRing })
        {
            TakeOff(ItemWearType.Ring, at, off);
        }

        cleared = off;
        return true;
    }

    /// <summary>
    /// Every slot emptied with <paramref name="slot"/> (<c>StructPlayer::putoffItem</c>): the left weapon goes with the
    /// right one, and a decorative weapon or shield with the piece it covers.
    /// </summary>
    public static IReadOnlyList<ItemWearType> TakenOffWith(ItemWearType slot, Func<ItemWearType, WornPiece?> at)
    {
        var off = new List<ItemWearType>();
        TakeOff(slot, at, off);
        return off;
    }

    private static void TakeOff(ItemWearType slot, Func<ItemWearType, WornPiece?> at, List<ItemWearType> off)
    {
        if (off.Contains(slot) || at(slot) is null)
        {
            return;
        }

        off.Add(slot);
        var leftWeapon = at(ItemWearType.Shield) is { IsWeapon: true };
        switch (slot)
        {
            case ItemWearType.Weapon:
                if (leftWeapon)
                {
                    TakeOff(ItemWearType.Shield, at, off);
                }

                TakeOff(ItemWearType.DecoWeapon, at, off);
                break;
            case ItemWearType.Shield:
            case ItemWearType.DecoWeapon when leftWeapon:
                TakeOff(ItemWearType.DecoShield, at, off);
                break;
        }
    }

    private static ItemWearType? Resolve(WornPiece item, ItemWearType requested, Func<ItemWearType, WornPiece?> at,
        Func<int, int> skillLevel)
    {
        switch (item.WearType)
        {
            case ItemWearType.Weapon:
                return requested switch
                {
                    ItemWearType.Weapon => ItemWearType.Weapon,
                    ItemWearType.Shield => DualWield.SlotOfLeftWeapon(item.Class, at(ItemWearType.Weapon)?.Class, skillLevel),
                    _ => null
                };

            case ItemWearType.Twohand:
                return requested is ItemWearType.Weapon or ItemWearType.Twohand ? ItemWearType.Weapon : null;

            case ItemWearType.Shield:
                return requested == ItemWearType.Shield
                       && (!item.IsBullet || at(ItemWearType.Weapon) is { IsRanged: true })
                    ? ItemWearType.Shield : null;

            case ItemWearType.Ring:
                // The first finger once, then the second, unless a two-finger ring gives both back.
                return requested is not (ItemWearType.Ring or ItemWearType.SecondRing) ? null
                    : at(ItemWearType.Ring) is { WearType: not ItemWearType.TwofingerRing } ? ItemWearType.SecondRing
                    : requested;

            case ItemWearType.TwofingerRing:
                return requested is ItemWearType.Ring or ItemWearType.TwofingerRing ? ItemWearType.Ring : null;

            case ItemWearType.DecoWeapon:
                return requested is ItemWearType.DecoWeapon or ItemWearType.DecoShield
                    ? DecoWeaponSlot(item, requested, at) : null;

            case ItemWearType.DecoShield:
                return requested == ItemWearType.DecoShield && at(ItemWearType.Shield) is { Class: ItemType.Shield }
                    ? ItemWearType.DecoShield : null;

            default:
                return ItemWearRules.IsWearableSlot(item.WearType) && requested == item.WearType ? requested : null;
        }
    }

    /// <summary>A decorative weapon covers the weapon of its own class: the right hand's first, then the left's.</summary>
    private static ItemWearType? DecoWeaponSlot(WornPiece item, ItemWearType requested, Func<ItemWearType, WornPiece?> at)
    {
        var slot = requested == ItemWearType.DecoShield && at(ItemWearType.DecoWeapon) is not null
                   && at(ItemWearType.Shield) is { IsWeapon: true }
            ? ItemWearType.DecoShield : ItemWearType.DecoWeapon;
        var covered = at(slot == ItemWearType.DecoWeapon ? ItemWearType.Weapon : ItemWearType.Shield);
        return covered is { IsWeapon: true } hand && (item.Class == AnyWeaponDeco || DecoOf(hand.Class) == item.Class)
            ? slot : null;
    }

    /// <summary>The first decorative weapons (2509000 to 2509027) name no weapon class: they cover any.</summary>
    private const ItemType AnyWeaponDeco = (ItemType)600;

    private static ItemType? DecoOf(ItemType weapon) => weapon switch
    {
        ItemType.OnehandSword => ItemType.DecoOnehandSword,
        ItemType.TwohandSword => ItemType.DecoTwohandSword,
        ItemType.Dagger => ItemType.DecoDagger,
        ItemType.TwohandSpear => ItemType.DecoTwohandSpear,
        ItemType.TwohandAxe => ItemType.DecoTwohandAxe,
        ItemType.OnehandMace => ItemType.DecoOnehandMace,
        ItemType.TwohandMace => ItemType.DecoTwohandMace,
        ItemType.HeavyBow => ItemType.DecoHeavyBow,
        ItemType.LightBow => ItemType.DecoLightBow,
        ItemType.Crossbow => ItemType.DecoCrossbow,
        ItemType.OnehandStaff => ItemType.DecoOnehandStaff,
        ItemType.TwohandStaff => ItemType.DecoTwohandStaff,
        ItemType.OnehandAxe => ItemType.DecoOnehandAxe,
        _ => null
    };

    /// <summary>What an item is to the slots, from its resource.</summary>
    public static WornPiece PieceOf(ItemWearFields fields) => new(fields.WearType, fields.Class);
}
