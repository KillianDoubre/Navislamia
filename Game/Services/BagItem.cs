using System;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>
/// The columns of an item that are read again after every change of a bag: its weight, its clocks, the counts the titles
/// watch and what a creature card shows. One light read serves them all instead of a whole bag each.
/// </summary>
public readonly record struct BagItem(long Id, long ItemResourceId, long Amount, ItemWearType WearInfo, uint Enhance,
    int EtherealDurability, int RemainingTime, DateTime? ExpiresAt, ElementalType ElementalEffectType,
    DateTime? ElementalEffectExpireTime, ItemFlag Flag)
{
    public static BagItem Of(ItemEntity item) => new(item.Id, item.ItemResourceId, item.Amount, item.WearInfo, item.Enhance,
        item.EtherealDurability, item.RemainingTime, item.ExpiresAt, item.ElementalEffectType, item.ElementalEffectExpireTime,
        item.Flag);
}
