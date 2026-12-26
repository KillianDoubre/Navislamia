using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>
/// The level gate of an item use, ported from <c>Player::IsUseableItem</c> in NGemity
/// (Chihiro/src/Entities/Player/Player.cpp:2088-2107): only the template's own use levels are
/// judged here. The item service checks cooldowns separately.
/// </summary>
public static class ItemUseRules
{
    public static ResultCode CheckUseLevel(int characterLevel, in ItemUseLevels levels)
    {
        // NGemity tests the ceiling first, so an item bounded on both ends reports LimitMax.
        if (levels.MaxLevel != 0 && levels.MaxLevel < characterLevel)
        {
            return ResultCode.LimitMax;
        }

        return levels.MinLevel <= characterLevel ? ResultCode.Success : ResultCode.LimitMin;
    }

    /// <summary>
    /// <c>onUseItem</c>'s HuntaHolic gate (GameMessage.cpp 2015, after the Secroute, siege and event map gates): inside
    /// HuntaHolic, lobby or dungeon, an item flagged <c>FLAG_CANT_USE_IN_HUNTAHOLIC</c> (bit 22) is refused with
    /// <c>NotActableInHuntaholic</c>; outside it, one flagged <c>FLAG_USABLE_IN_ONLY_HUNTAHOLIC</c> (bit 23) with
    /// <c>ActableOnlyInHuntaholic</c> — the Bear Road potions, buffs and bombs.
    /// </summary>
    public static ResultCode CheckHuntaholic(int useFlags, bool inHuntaholic)
    {
        if (inHuntaholic)
        {
            return HasFlag(useFlags, ItemUseFlag.CantUseInHuntaholic) ? ResultCode.NotActableInHuntaholic : ResultCode.Success;
        }

        return HasFlag(useFlags, ItemUseFlag.UsableInOnlyHuntaholic) ? ResultCode.ActableOnlyInHuntaholic : ResultCode.Success;
    }

    /// <summary>
    /// <c>onUseItem</c>'s Deathmatch gate: inside Deathmatch, <c>FLAG_CANT_USE_IN_DEATHMATCH</c> (bit 24) answers
    /// <c>NotActableInDeathmatch</c>; outside it, <c>FLAG_USABLE_IN_ONLY_DEATHMATCH</c> (bit 25) answers
    /// <c>ActableOnlyInDeathMatch</c>.
    /// </summary>
    public static ResultCode CheckDeathmatch(int useFlags, bool inDeathmatch)
    {
        if (inDeathmatch)
        {
            return HasFlag(useFlags, ItemUseFlag.CantUseInDeathmatch) ? ResultCode.NotActableInDeathmatch : ResultCode.Success;
        }

        return HasFlag(useFlags, ItemUseFlag.UsableInOnlyDeathmatch) ? ResultCode.ActableOnlyInDeathMatch : ResultCode.Success;
    }

    /// <summary>
    /// The passes of the Hidden Village are of the type nobody uses (<c>Etc</c>): the item shop opens them. One that is in a bag
    /// all the same, given by the staff, is used like any other.
    /// </summary>
    public static bool IsHiddenVillagePass(in DataAccess.Repositories.Interfaces.ItemUseFields fields) =>
        fields.OptTypes is not null && System.Array.IndexOf(fields.OptTypes, (short)DataAccess.Entities.Enums.ItemEffectInstant.HiddenVillagePass) >= 0;

    /// <summary><c>IsSupplyItem</c> or <c>IsUsingItem</c>: a sword, a card or a cube is not something one uses.</summary>
    public static bool IsUsableType(ItemBaseType type) => type is ItemBaseType.Supply or ItemBaseType.Use or ItemBaseType.UseCard;

    /// <summary>
    /// <c>onUseItem</c>'s gates on what the player is doing and where it stands, in the official order. The client greys
    /// most of these items by itself, so only a request it did not write gets here with one.
    /// </summary>
    public static ResultCode CheckSituation(int useFlags, in ItemUseSituation situation)
    {
        if (situation.Moving && (HasFlag(useFlags, ItemUseFlag.Warp) || HasFlag(useFlags, ItemUseFlag.CantUseMoving)))
        {
            return ResultCode.NotActable;
        }

        if (situation.Sitting && HasFlag(useFlags, ItemUseFlag.CantUseSit)) return ResultCode.NotActable;
        if (!situation.Sitting && HasFlag(useFlags, ItemUseFlag.UsableOnlySitting)) return ResultCode.NotActable;
        if (situation.InSecroute && HasFlag(useFlags, ItemUseFlag.CantUseInSecroute)) return ResultCode.NotActableInSecroute;
        if (situation.InSiegeOrRaid && HasFlag(useFlags, ItemUseFlag.CantUseInRaidSiege)) return ResultCode.NotActableInSiegeOrRaid;
        if (situation.InEventMap && HasFlag(useFlags, ItemUseFlag.CantUseInEventmap)) return ResultCode.NotActableInEventMap;
        if (situation.InSecretDungeon && HasFlag(useFlags, ItemUseFlag.CantUseInSecretDungeon)) return ResultCode.NotActableInSecretDungeon;
        return ResultCode.Success;
    }

    /// <summary><see cref="ItemUseFlag"/> members are bit indexes of the bitset, not masks.</summary>
    public static bool HasFlag(int useFlags, ItemUseFlag flag) => (useFlags & (1 << (int)flag)) != 0;

    /// <summary>
    /// NGemity's <c>Player::UseItem</c> (Player.cpp:2179) erases one unit of every used item except
    /// <c>TYPE_USE</c> (6), the reusable type — the same value as <see cref="ItemBaseType.Use"/>,
    /// which holds 404 resources in the imported data.
    /// </summary>
    public static bool IsConsumedOnUse(ItemBaseType baseType)
    {
        return baseType != ItemBaseType.Use;
    }
}

/// <summary>What <see cref="ItemUseRules.CheckSituation"/> judges of a player.</summary>
public readonly record struct ItemUseSituation(bool Moving = false, bool Sitting = false, bool InSecroute = false,
    bool InSiegeOrRaid = false, bool InEventMap = false, bool InSecretDungeon = false);
