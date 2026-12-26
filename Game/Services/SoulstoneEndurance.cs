using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>What a repair will do: the lak it takes and the points each item gets back, or the refusal.</summary>
public sealed record SoulstoneRepairPlan(ResultCode Code, int Lak, IReadOnlyList<(ItemEntity Item, int Points)> Items)
{
    public static SoulstoneRepairPlan Refused(ResultCode code) => new(code, 0, Array.Empty<(ItemEntity, int)>());
}

/// <summary>
/// The endurance of a socketed item (<c>StructItem::GetMaxEndurance</c>, <c>GameRule::ENDURANCE_REDUCE_ON_*</c>): the sum of
/// its stones', spent by fighting. At 0 the stones stop giving anything until they are repaired.
/// </summary>
public static class SoulstoneEndurance
{
    public const int PerSwing = 500;
    public const int PerSkill = 1000;
    public const int PerHitTaken = 75;

    /// <summary>One endurance point of the client's window: what a repair is counted in.</summary>
    public const int Point = 100_000;

    private const double LakPerPoint = 1.2;

    private static readonly ItemWearType[] Worn =
        { ItemWearType.Armor, ItemWearType.Helm, ItemWearType.Glove, ItemWearType.Boots, ItemWearType.Mantle };

    public static bool HasStone(ItemEntity item) => item.SocketItemIds is { } sockets && Array.Exists(sockets, code => code != 0);

    public static int Of(long itemResourceId, IItemMatchCatalog items) =>
        items?.TryGetFields(itemResourceId, out var row) == true ? Math.Max(0, row.Mix?.Endurance ?? 0) : 0;

    /// <summary>The sum of the stones' endurance, or the item's own when it holds none.</summary>
    public static int Max(ItemEntity item, IItemMatchCatalog items)
    {
        var stones = (item.SocketItemIds ?? Array.Empty<long>()).Where(code => code != 0).Sum(code => (long)Of(code, items));
        return stones > 0 ? (int)Math.Min(int.MaxValue, stones) : Of(item.ItemResourceId, items);
    }

    public static int Points(int endurance) => (Math.Max(0, endurance) + Point - 1) / Point;

    /// <summary>The worn slots one event wears: the weapon that swung, both hands for a skill, the armour for a hit taken.</summary>
    public static bool Reaches(ItemWearType slot, bool attacker, EtherealHit hit) => !attacker
        ? Array.IndexOf(Worn, slot) >= 0
        : slot == (hit == EtherealHit.LeftHand ? ItemWearType.Shield : ItemWearType.Weapon);

    /// <summary>
    /// <c>onRepairSoulStone</c>. The same item named twice counts once: the official charged it twice for one repair.
    /// </summary>
    public static SoulstoneRepairPlan Plan(IEnumerable<uint> handles, IReadOnlyCollection<ItemEntity> carried, int lak,
        IItemMatchCatalog items)
    {
        var plan = new List<(ItemEntity Item, int Points)>();
        foreach (var handle in handles.Where(handle => handle != 0).Distinct())
        {
            var item = carried.FirstOrDefault(entry => (uint)entry.Id == handle && entry.Amount > 0
                && entry.StorageId is null && entry.AuctionId is null);
            if (item is null) return SoulstoneRepairPlan.Refused(ResultCode.NotExist);

            var points = Max(item, items) / Point - Points(item.Endurance);
            if (!HasStone(item) || points <= 0
                || item.Flag != ItemFlag.None && (unchecked((uint)item.Flag) & 1u << (int)ItemFlag.Failed) != 0)
            {
                return SoulstoneRepairPlan.Refused(ResultCode.NotActable);
            }

            plan.Add((item, points));
        }

        if (plan.Count == 0) return SoulstoneRepairPlan.Refused(ResultCode.NotActable);

        var cost = (int)(plan.Sum(entry => entry.Points) * LakPerPoint + 0.9);
        if (lak >= cost) return new SoulstoneRepairPlan(ResultCode.Success, cost, plan);

        // Short of lak, one item alone is repaired for all there is.
        var affordable = (int)(lak / LakPerPoint);
        return plan.Count > 1 || affordable <= 0
            ? SoulstoneRepairPlan.Refused(ResultCode.NotEnoughMoney)
            : new SoulstoneRepairPlan(ResultCode.Success, lak, new[] { (plan[0].Item, affordable) });
    }
}
