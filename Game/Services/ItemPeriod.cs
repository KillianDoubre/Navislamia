using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>
/// The life of an item of limited duration (<c>available_period</c>, <c>decrease_type</c>). One that decreases always
/// carries <see cref="ItemEntity.ExpiresAt"/> alone. One that decreases in the game carries its seconds left in
/// <see cref="ItemEntity.RemainingTime"/> as well: the clock runs while its owner plays and is paused the rest of the time.
/// </summary>
public static class ItemPeriod
{
    /// <summary>To call when the item is made: its period begins (<c>StructItem::AllocItem</c>).</summary>
    public static void Begin(ItemEntity item, IItemMatchCatalog catalog)
    {
        if (catalog is null || !catalog.TryGetFields(item.ItemResourceId, out var row)) return;
        Begin(item, row.Birth.Period, row.Birth.Decrease == ItemDecreaseTimeType.DecreaseInGame);
    }

    public static void Begin(ItemEntity item, int seconds, bool inGame)
    {
        if (seconds <= 0) return;
        item.RemainingTime = inGame ? seconds : 0;
        item.ExpiresAt = DateTime.UtcNow.AddSeconds(seconds);
    }

    public static bool IsLimited(ItemEntity item) => item.ExpiresAt is not null || item.RemainingTime > 0;

    public static bool IsExpired(ItemEntity item, DateTime now) => item.ExpiresAt is { } end && end <= now;

    /// <summary><c>remain_time</c> of the client's item record: 0 for a permanent item, never 0 for a limited one.</summary>
    public static int SecondsLeft(ItemEntity item) => SecondsLeft(item, DateTime.UtcNow);

    public static int SecondsLeft(ItemEntity item, DateTime now) =>
        item.ExpiresAt is { } end ? Seconds(end - now) : Math.Max(0, item.RemainingTime);

    /// <summary>The time a temporary element of the item has left, 0 for none or one that stays.</summary>
    public static int ElementSecondsLeft(ItemEntity item) =>
        item.ElementalEffectExpireTime is { } end && item.ElementalEffectType != ElementalType.None ? Seconds(end - DateTime.UtcNow) : 0;

    /// <summary>The owner leaves, or the item goes to the storage: an in-game clock stops with what it has left.</summary>
    public static bool Pause(ItemEntity item, DateTime now)
    {
        if (item.RemainingTime <= 0 || item.ExpiresAt is null) return false;
        item.RemainingTime = SecondsLeft(item, now);
        item.ExpiresAt = null;
        return true;
    }

    /// <summary>The owner enters the world, or takes the item back: an in-game clock runs again.</summary>
    public static bool Resume(ItemEntity item, DateTime now)
    {
        if (item.RemainingTime <= 0) return false;
        item.ExpiresAt = now.AddSeconds(item.RemainingTime);
        return true;
    }

    /// <summary>A save while the clock runs: a server that stops there gives back what was left at the save.</summary>
    public static bool Mark(ItemEntity item, DateTime now)
    {
        if (item.RemainingTime <= 0 || item.ExpiresAt is null) return false;
        item.RemainingTime = SecondsLeft(item, now);
        return true;
    }

    /// <summary>When the next of <paramref name="items"/> or of their elements runs out, null for never.</summary>
    public static DateTime? Next(IEnumerable<ItemEntity> items) => Next(items.Select(BagItem.Of));

    /// <inheritdoc cref="Next(IEnumerable{ItemEntity})"/>
    public static DateTime? Next(IEnumerable<BagItem> items)
    {
        DateTime? next = null;
        foreach (var item in items)
        {
            if (item.ExpiresAt is { } end && (next is null || end < next)) next = end;
            if (item.ElementalEffectExpireTime is { } element && item.ElementalEffectType != ElementalType.None
                && (next is null || element < next)) next = element;
        }

        return next;
    }

    private static int Seconds(TimeSpan left) => (int)Math.Clamp(Math.Ceiling(left.TotalSeconds), 1, int.MaxValue);
}
