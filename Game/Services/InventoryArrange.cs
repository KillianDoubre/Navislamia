using System;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>
/// What an item is sorted by. The official comparator stops at the resource and leaves its ties to chance; the best
/// enhanced first is the 2015 server's, and the item id keeps a second sort from moving anything.
/// </summary>
public readonly record struct ItemOrderKey(ulong ResourceKey, long Enhance, long ItemId) : IComparable<ItemOrderKey>
{
    public static ItemOrderKey Of(ItemEntity item, IItemSortCatalog catalog) =>
        new(catalog.GetResourceKey(item.ItemResourceId), item.Enhance, item.Id);

    public int CompareTo(ItemOrderKey other)
    {
        var result = ResourceKey.CompareTo(other.ResourceKey);
        if (result == 0) result = other.Enhance.CompareTo(Enhance);
        return result != 0 ? result : ItemId.CompareTo(other.ItemId);
    }
}

public static class InventoryArrange
{
    public const int FirstIndex = 1;

    /// <summary>
    /// The place of each <c>ItemResource.type</c> (0..7) in a sorted bag: armour and weapons, cards, cubes, charms,
    /// soulstones, reusable items, consumables, then the rest. Table of <c>StructInventory::_ItemArrangeGreater</c>, read in
    /// the Epic 7 server (<c>CaptainHerlockServer.exe</c> 2011-12, <c>0x1400ab2e0</c>).
    /// </summary>
    private static readonly byte[] TypeOrder = { 7, 0, 1, 6, 2, 3, 5, 4 };

    private const int TypeShift = 32;

    /// <summary>The official order: the type, then the item code.</summary>
    public static ulong BuildResourceKey(int type, long resourceId)
    {
        var order = (uint)type < TypeOrder.Length ? TypeOrder[type] : TypeOrder.Length;
        return (ulong)order << TypeShift | (uint)resourceId;
    }

    /// <summary>An item without a resource comes after all the others.</summary>
    public static ulong BuildUnknownResourceKey(long resourceId) => BuildResourceKey(TypeOrder.Length, resourceId);

    /// <summary>
    /// Numbers the bag 1, 2, 3… when it is not already. The items keep the order they are in, as the client does when one
    /// leaves (<c>SInventoryMgr::_onEraseItem</c>): numbering them in the order they were loaded undid the player's own.
    /// One that was never given a place comes last, where the client shows it.
    /// </summary>
    public static bool EnsureContiguousIndices(ItemEntity[] bag)
    {
        if (IsContiguous(bag))
        {
            return false;
        }

        Renumber(bag.OrderBy(item => item.Idx < FirstIndex).ThenBy(item => item.Idx).ThenBy(item => item.Id).ToArray());
        return true;
    }

    public static bool Apply(ItemEntity[] items, ItemOrderKey[] keys)
    {
        Array.Sort(keys, items);
        return Renumber(items);
    }

    private static bool Renumber(ItemEntity[] items)
    {
        var changed = false;
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Idx == i + FirstIndex)
            {
                continue;
            }

            items[i].Idx = i + FirstIndex;
            changed = true;
        }

        return changed;
    }

    private static bool IsContiguous(ItemEntity[] bag)
    {
        var seen = new bool[bag.Length];
        foreach (var item in bag)
        {
            var slot = item.Idx - FirstIndex;
            if (slot < 0 || slot >= bag.Length || seen[slot])
            {
                return false;
            }

            seen[slot] = true;
        }

        return true;
    }
}
