using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services.Creatures;

namespace Navislamia.Game.Services;

/// <summary>What the ethereal stone gave: each item with its points, and what the stone holds after it.</summary>
public sealed record EtherealTransferResult(ResultCode Code, IReadOnlyList<(ItemEntity Item, int Points)> Items, long Stone)
{
    public static EtherealTransferResult Refused(ResultCode code) =>
        new(code, Array.Empty<(ItemEntity, int)>(), 0);
}

/// <summary>
/// The character's ethereal stone poured into its equipment (<c>onTransmitEtherealDurability</c> 263 and
/// <c>onTransmitEtherealDurabilityToEquipment</c> 264). It works in points of 10 000, the unit of the tooltips, and
/// always leaves one point in the stone. An item at zero is not recovered here: that takes a craft.
/// </summary>
public static class EtherealTransfer
{
    public const int Point = 10_000;

    /// <summary>The slots <c>MAX_ITEM_REPAIR</c> covers.</summary>
    private const int RepairedSlots = 12;

    /// <summary>
    /// The points an item takes to reach <paramref name="rate"/> of its maximum, 0 when it is worn out or already there.
    /// </summary>
    public static int Points(int current, int max, long stone, decimal rate = 1m)
    {
        if (current <= 0 || max <= current || rate is <= 0m or > 1m) return 0;
        var missing = (long)(max * rate) - current;
        return (int)Math.Max(0, Math.Min(missing / Point, stone / Point - 1));
    }

    /// <summary>Moves <paramref name="points"/> from the stone to the item.</summary>
    public static void Move(CharacterEntity character, ItemEntity item, int points)
    {
        character.EtherealStoneDurability -= points * Point;
        item.EtherealDurability += points * Point;
    }

    /// <summary>What 264 refills, in its order: the spare weapon and shield, the belt's boss card, then the worn slots.</summary>
    public static IEnumerable<ItemEntity> Equipment(ICollection<ItemEntity> items, IReadOnlyCollection<long> belt,
        IItemMatchCatalog catalog)
    {
        ItemEntity At(int slot) => items.FirstOrDefault(item => ItemWearRules.IsWornByPlayerAt(item, (ItemWearType)slot));

        return new[] { At((int)ItemWearType.SpareWeapon), At((int)ItemWearType.SpareShield) }
            .Concat(items.Where(item => belt.Contains(item.Id) && catalog.TryGetFields(item.ItemResourceId, out var row)
                && row.Group == ItemGroup.EquipmentOnBelt))
            .Concat(Enumerable.Range(0, RepairedSlots).Select(At))
            .Where(item => item is not null);
    }

    /// <summary>A card at the creature farm is out of the bag.</summary>
    public static bool IsReachable(ItemEntity item) => item is not null && !CreatureFarmRules.IsFarmed(item.Flag);
}
