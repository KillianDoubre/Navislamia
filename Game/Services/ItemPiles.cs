using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>
/// How an item received joins a pile the bag or the storage already holds: the official
/// <c>StructInventory::Push</c> → <c>Join</c> → <c>FindJoinablePair</c> (StructInventory.cpp:18, :39, :256), the first
/// item of the container with the same code, enhance and level, both being <c>IsJoinable</c>.
/// </summary>
public static class ItemPiles
{
    /// <summary>
    /// The pile <paramref name="item"/> joins, or null when it takes a row of its own. A worn pile counts, as in the
    /// official test: arrows picked up fill the quiver. An item with sockets or a remaining time of its own stays
    /// alone, which the official does not need to say: its joinable items have neither, and joining would lose them.
    /// </summary>
    public static ItemEntity FindJoinable(IEnumerable<ItemEntity> container, ItemEntity item, IItemUseCatalog flags)
    {
        if (container is null || item is null || flags is null) return null;
        var useFlags = flags.UseFlags((int)item.ItemResourceId);
        if (!ItemObtainedNotice.IsJoinable(useFlags, item.Flag)) return null;

        ItemEntity first = null;
        foreach (var pile in container)
        {
            if (!ReferenceEquals(pile, item) && pile.ItemResourceId == item.ItemResourceId && pile.Enhance == item.Enhance
                && LevelOf(pile) == LevelOf(item) && pile.Amount > 0 && pile.AuctionId is null && pile.StorageId is null
                && pile.EquippedBySummonId is null && pile.RemainingTime == item.RemainingTime && pile.ExpiresAt == item.ExpiresAt
                && SameSockets(pile.SocketItemIds, item.SocketItemIds) && ItemObtainedNotice.IsJoinable(useFlags, pile.Flag)
                && (first is null || pile.Idx < first.Idx))
            {
                first = pile;
            }
        }

        return first;
    }

    /// <summary>
    /// Adds <paramref name="item"/>'s units to the pile it joins and returns that pile, or null when there is none:
    /// the caller then keeps or creates the row, and deletes a row that joined.
    /// </summary>
    public static ItemEntity Join(IEnumerable<ItemEntity> container, ItemEntity item, IItemUseCatalog flags)
    {
        var pile = FindJoinable(container, item, flags);
        if (pile is not null) pile.Amount = checked(pile.Amount + item.Amount);
        return pile;
    }

    /// <summary>
    /// Gathers the piles of a bag filled before items joined: each one left over goes onto the pile it joins and out
    /// of <paramref name="container"/>. Returns those rows, for the caller to delete. A worn pile is always the one kept.
    /// </summary>
    public static IReadOnlyList<ItemEntity> Merge(ICollection<ItemEntity> container, IItemUseCatalog flags)
    {
        if (container is null || flags is null) return Array.Empty<ItemEntity>();
        var kept = new List<ItemEntity>(container.Count);
        var joined = new List<ItemEntity>();
        foreach (var item in container.OrderBy(i => i.WearInfo == ItemWearType.None).ThenBy(i => i.Idx).ToArray())
        {
            if (item.WearInfo == ItemWearType.None && item.EquippedBySummonId is null && item.AuctionId is null
                && item.StorageId is null && Join(kept, item, flags) is not null)
            {
                container.Remove(item);
                joined.Add(item);
            }
            else
            {
                kept.Add(item);
            }
        }

        return joined;
    }

    /// <summary>Items were written at level 0 before <c>AddItemAsync</c> wrote 1, the official first level.</summary>
    private static uint LevelOf(ItemEntity item) => Math.Max(1, item.Level);

    private static bool SameSockets(long[] one, long[] other)
    {
        for (var i = 0; i < Math.Max(one?.Length ?? 0, other?.Length ?? 0); i++)
        {
            if ((i < one?.Length ? one[i] : 0) != (i < other?.Length ? other[i] : 0)) return false;
        }

        return true;
    }
}
