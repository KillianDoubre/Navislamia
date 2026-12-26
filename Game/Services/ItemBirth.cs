using System;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>What a resource gives an item when it is made: <c>level</c>, <c>enhance</c> and <c>status_flag</c>.</summary>
/// <param name="Single">The item has no <c>FLAG_JOIN</c>: a row holds one of it.</param>
/// <param name="Period">The seconds it lasts (<c>available_period</c>), 0 for ever.</param>
public readonly record struct ItemBirthFields(int Level, int Enhance, int Flags, bool Single = false, int Period = 0,
    ItemDecreaseTimeType Decrease = ItemDecreaseTimeType.Permanent);

/// <summary>
/// How an item starts (<c>StructItem::AllocItem</c>) and how it is copied. Every new row goes through here: some 2 700
/// items of the 7.3 are made at level 6 or 10 and up to +20, and 47 creature cards already hold their creature.
/// </summary>
public static class ItemBirth
{
    /// <summary>The level or enhancement written in the resource, the official default of -1.</summary>
    public const int FromResource = -1;

    /// <summary>To call before the item looks for a pile to join: both are part of what makes two items the same.</summary>
    public static void Apply(ItemEntity item, IItemMatchCatalog catalog, int level = FromResource, int enhance = FromResource)
    {
        var known = catalog is not null && catalog.TryGetFields(item.ItemResourceId, out var row) ? row : default;
        item.Level = (uint)Math.Max(1, level == FromResource ? known.Birth.Level : level);
        item.Enhance = (uint)Math.Max(known.Group == ItemGroup.Skillcard ? 1 : 0,
            enhance == FromResource ? known.Birth.Enhance : enhance);
        if (known.Birth.Flags != 0) item.Flag = (ItemFlag)known.Birth.Flags;
        if (known.Birth.Single) item.Amount = Math.Min(item.Amount, 1);
        EtherealWearRules.Initialize(item, catalog);
        ItemPeriod.Begin(item, catalog);
    }

    /// <summary>
    /// <paramref name="count"/> units with everything that makes <paramref name="source"/> what it is, in the bag of nobody
    /// yet: its owner, its place and what holds it stay behind.
    /// </summary>
    public static ItemEntity Copy(ItemEntity source, long count) => new()
    {
        ItemResourceId = source.ItemResourceId,
        Amount = count,
        Level = source.Level,
        Enhance = source.Enhance,
        EtherealDurability = source.EtherealDurability,
        Endurance = source.Endurance,
        Flag = source.Flag,
        AppearanceCode = source.AppearanceCode,
        GenerateBySource = source.GenerateBySource,
        WearInfo = ItemWearType.None,
        SocketItemIds = source.SocketItemIds?.ToArray(),
        RandomOptionTypes = source.RandomOptionTypes?.ToArray(),
        RandomOptionVars = source.RandomOptionVars?.ToArray(),
        RandomOptionValues = source.RandomOptionValues?.ToArray(),
        RemainingTime = source.RemainingTime,
        ExpiresAt = source.ExpiresAt,
        ElementalEffectType = source.ElementalEffectType,
        ElementalEffectExpireTime = source.ElementalEffectExpireTime,
        ElementalEffectAttackPoint = source.ElementalEffectAttackPoint,
        ElementalEffectMagicPoint = source.ElementalEffectMagicPoint
    };
}
