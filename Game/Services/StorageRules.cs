using System;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>
/// The decisions the storage path takes before anything moves, ported from <c>WorldSession::onStorage</c> in
/// NGemity (Chihiro/src/Network/GameNetwork/WorldSession.cpp:1590-1676) and from the account-scoped container
/// both references query (rzgame/src/Database/DB_StorageItem.cpp:7;
/// Chihiro/src/Database/Implementation/CharacterDatabase.cpp:93-97). The four divergences assumed here:
/// an unknown mode is refused instead of silently dropped, an
/// insufficient balance is refused instead of silently ignored, an over-large count is clamped instead of
/// dropped, and the storage is commanded by the account rather than the character.
/// </summary>
public static class StorageRules
{
    /// <summary>Inventory to storage, object (<c>ITEM_INVENTORY_TO_STORAGE</c>, WorldSession.h:23).</summary>
    public const byte ItemToStorage = 0;

    /// <summary>Storage to inventory, object (<c>ITEM_STORAGE_TO_INVENTORY</c>, WorldSession.h:24).</summary>
    public const byte ItemToInventory = 1;

    /// <summary>Inventory to storage, gold (<c>GOLD_INVENTORY_TO_STORAGE</c>, WorldSession.h:26).</summary>
    public const byte GoldToStorage = 2;

    /// <summary>Storage to inventory, gold (<c>GOLD_STORAGE_TO_INVENTORY</c>, WorldSession.h:27).</summary>
    public const byte GoldToInventory = 3;

    /// <summary>Window closed (<c>STORAGE_CLOSE</c>, WorldSession.h:29).</summary>
    public const byte CloseMode = 4;

    /// <summary>
    /// The stacks a storage holds: the official server's <c>game.max_storage_item_count</c>
    /// default.
    /// </summary>
    public const int Capacity = 1000;

    /// <summary>
    /// The verdict of a gold move, in the order the official <c>onStorage</c> tests it: the source must hold
    /// the amount (<c>NotEnoughMoney</c>, 10), then the destination must stay within its ceiling
    /// (<c>TooMuchMoney</c>, 53) — <see cref="GoldRules.MaxStored"/> for a deposit,
    /// <see cref="GoldRules.MaxCarried"/> for a withdrawal.
    /// </summary>
    public static ResultCode JudgeGold(bool toStorage, long amount, long carried, long stored)
    {
        var source = toStorage ? carried : stored;
        if (amount <= 0 || source < amount)
        {
            return ResultCode.NotEnoughMoney;
        }

        return toStorage
            ? GoldRules.Fits(stored, amount, GoldRules.MaxStored) ? ResultCode.Success : ResultCode.TooMuchMoney
            : GoldRules.Fits(carried, amount, GoldRules.MaxCarried) ? ResultCode.Success : ResultCode.TooMuchMoney;
    }

    /// <summary>
    /// rzu types the field <c>int8_t</c> and NGemity switches on it with no bound check
    /// (WorldSession.cpp:1600), so 5..255 fall into its silent <c>default: break</c>
    /// (WorldSession.cpp:1673-1675). Navislamia refuses them instead.
    /// </summary>
    public static bool IsKnownMode(byte mode) => mode <= CloseMode;

    /// <summary>The two modes that carry a gold amount.</summary>
    public static bool IsGoldMode(byte mode) => mode is GoldToStorage or GoldToInventory;

    /// <summary>Whether the mode moves the handled stack out of the inventory (0, 2) or back into it (1, 3).</summary>
    public static bool MovesToStorage(byte mode) => mode is ItemToStorage or GoldToStorage;

    /// <summary>
    /// The units actually moved. NGemity drops the request when <c>count</c> exceeds the stack
    /// (<c>Player::MoveStorageToInventory</c>, Player.cpp:2983-2987, returns <c>false</c> without an
    /// answer), the repository clamps everywhere instead — the clamp is kept because the item
    /// frames then report the real quantity. A non-positive request or an empty stack moves nothing.
    /// </summary>
    public static long MoveCount(long requested, long available)
        => requested <= 0 || available <= 0 ? 0 : Math.Min(requested, available);

    /// <summary>
    /// An inventory row: the item table holds one row per owned stack and the inventory side is
    /// discriminated by the character (<c>account_id = 0 AND owner_id = ?</c>,
    /// CharacterDatabase.cpp:53).
    /// </summary>
    public static bool IsInventoryRow(ItemEntity item, long characterId) => item.CharacterId == characterId;

    /// <summary>
    /// NGemity refuses to store a worn item: <c>Player::MoveInventoryToStorage</c> starts with
    /// <c>IsErasable</c> (Player.cpp:3000-3002) whose wear clause is
    /// <c>GetItemWearType() != WEAR_NONE → false</c> (Player.cpp:3142-3143). Without it a worn stack would
    /// leave the inventory list while its bonus stayed on the character. An unworn row holds
    /// <see cref="ItemWearType.None"/>, the value <c>CharacterService.AddItemAsync</c> writes and
    /// <c>GameActions</c> reads to build the wear info. The other clauses of <c>IsErasable</c> (owner
    /// handle, bound skill card, bound summon card) are <c>ItemRights</c>'.
    /// </summary>
    public static bool IsStorable(ItemEntity item) => item.WearInfo == ItemWearType.None;

    /// <summary>
    /// A storage row: the same table, discriminated by the account and with no owning character, no
    /// auction and no keeping (<c>account_id = ? AND owner_id = 0 AND auction_id = 0 AND keeping_id = 0</c>,
    /// CharacterDatabase.cpp:93-97). The last two conditions keep auction rows — which
    /// <c>ItemStorageEntity</c> also uses — out of the storage list.
    /// </summary>
    public static bool IsStorageRow(ItemEntity item, int accountId)
        => item.CharacterId is null
           && item.AccountId == accountId
           && item.AuctionId is null
           && item.StorageId is null;

    /// <summary>
    /// Puts a row on one side of the account/character split: the storage side is carried by
    /// <see cref="ItemEntity.AccountId"/> with <see cref="ItemEntity.CharacterId"/> left empty, the
    /// inventory side by the character with no account column — the shape NGemity's two queries read.
    /// </summary>
    public static void Own(ItemEntity item, bool storage, long characterId, int accountId)
    {
        item.CharacterId = storage ? null : characterId;
        item.AccountId = storage ? accountId : null;
        // The storage has no in-game clock of its own: it stands still there.
        if (storage) ItemPeriod.Pause(item, DateTime.UtcNow);
        else ItemPeriod.Resume(item, DateTime.UtcNow);
    }

    /// <summary>
    /// The row a partial move creates in the destination list: the same object with a unit count of its
    /// own and the destination slot. The item-defining columns are copied so both halves stay identical
    /// on the wire; the ownership columns follow the source and are re-righted by
    /// <see cref="Own"/>, and no link that belongs to the source row (auction, keeping, summon
    /// equipment) is carried over.
    /// </summary>
    public static ItemEntity Divide(ItemEntity item, long amount, int index)
    {
        var copy = ItemBirth.Copy(item, amount);
        copy.CharacterId = item.CharacterId;
        copy.AccountId = item.AccountId;
        copy.Idx = index;
        return copy;
    }
}
