using System;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// What a player may do with an item of its bag: the official <c>IsErasable</c> family (<c>IsSellable</c>,
/// <c>IsTradable</c>, <c>IsDropable</c>, <c>MoveInventoryToStorage</c>, <c>IsDonatable</c>, <c>IsMixable</c>). The client
/// greys the button of an item it knows to be bound; a request that names it anyway is judged here. Every way an item
/// leaves a bag asks this class, where the units are removed and not only where the request is read.
/// </summary>
public sealed class ItemRights
{
    /// <summary>The rules the session alone proves, without the item table: the tests and tools that have none.</summary>
    public static readonly ItemRights SessionOnly = new(null, null);

    private const uint FailedMask = 1u << (int)ItemFlag.Failed;
    private const uint TamingMask = 1u << (int)ItemFlag.Taming;

    private readonly IItemUseCatalog _flags;
    private readonly IItemMatchCatalog _items;

    public ItemRights(IItemUseCatalog flags, IItemMatchCatalog items)
    {
        _flags = flags;
        _items = items;
    }

    /// <summary>In the bag, worn by nobody, held by no creature nor pet, and not a skill card bound to its bearer.</summary>
    public bool IsErasable(ConnectionInfo info, ItemEntity item) =>
        IsLoose(item) && Creatures.HeldItemRules.IsErasable(info, item.Id);

    /// <summary>The part of <see cref="IsErasable"/> the row itself proves, what <c>CharacterService</c> can judge.</summary>
    public bool IsLoose(ItemEntity item) =>
        item is not null && item.WearInfo == ItemWearType.None && item.EquippedBySummonId is null
        && item.StorageId is null && item.AuctionId is null && !IsBoundSkillCard(item);

    /// <summary>An item with an ethereal durability that has none left.</summary>
    public bool IsExhausted(ItemEntity item) => EtherealWearRules.Exhausted(item, _items);

    public bool IsSellable(ConnectionInfo info, ItemEntity item) =>
        IsErasable(info, item) && !IsTaming(info, item) && !Has(item, ItemUseFlag.CantSell);

    /// <summary>Trade, booth and auction.</summary>
    public bool IsTradable(ConnectionInfo info, ItemEntity item) =>
        IsErasable(info, item) && !IsTaming(info, item) && !Has(item, ItemUseFlag.CantTrade) && !IsFailed(item)
        && !IsExhausted(item);

    /// <summary>A cash item never falls: the official <c>bCashItemDropable</c> is off.</summary>
    public bool IsDroppable(ConnectionInfo info, ItemEntity item) =>
        IsErasable(info, item) && !IsTaming(info, item) && !Has(item, ItemUseFlag.CantDrop) && !IsFailed(item)
        && !Has(item, ItemUseFlag.Cashitem);

    /// <summary>The part of the storage rule the row itself proves; the session's is judged when the request is read.</summary>
    public bool IsStorable(ItemEntity item) =>
        !IsBoundSkillCard(item) && !HasInstanceFlag(item, TamingMask) && !Has(item, ItemUseFlag.CantStorage);

    /// <summary>
    /// The official handler lets a worn piece be given away (it only looks at the bag slot), which leaves its statistics
    /// on the donor: a gift must be erasable here like everything that leaves the bag.
    /// </summary>
    public bool IsDonatable(ConnectionInfo info, ItemEntity item) =>
        IsErasable(info, item) && !IsTaming(info, item) && !Has(item, ItemUseFlag.CantDonate);

    /// <summary><c>FLAG_CANT_ENHANCE</c>, judged before the rest because it answers another code.</summary>
    public bool IsMixForbidden(ItemEntity item) => Has(item, ItemUseFlag.CantEnhance);

    public bool Has(ItemEntity item, ItemUseFlag flag) =>
        _flags is not null && ItemUseRules.HasFlag(_flags.UseFlags((int)item.ItemResourceId), flag);

    /// <summary>
    /// Whether two items are the same make, what <c>onSellToBooth</c> compares: a buying booth that shows a +10 sword is
    /// not sold a +0 one.
    /// </summary>
    public static bool IsSameMake(ItemEntity a, ItemEntity b)
    {
        if (a.ItemResourceId != b.ItemResourceId || a.Level != b.Level || a.Enhance != b.Enhance || a.Flag != b.Flag
            || a.Endurance != b.Endurance || a.AppearanceCode != b.AppearanceCode)
        {
            return false;
        }

        var length = Math.Max(a.SocketItemIds?.Length ?? 0, b.SocketItemIds?.Length ?? 0);
        for (var i = 0; i < length; i++)
        {
            if (SocketAt(a, i) != SocketAt(b, i)) return false;
        }

        return true;
    }

    private static long SocketAt(ItemEntity item, int index) =>
        item.SocketItemIds is { } sockets && index < sockets.Length ? sockets[index] : 0;

    private bool IsBoundSkillCard(ItemEntity item) =>
        _items is not null && _items.TryGetFields(item.ItemResourceId, out var fields)
        && fields.Group == ItemGroup.Skillcard && SkillCardBindRules.IsBound(item);

    private static bool IsTaming(ConnectionInfo info, ItemEntity item) =>
        info.TamingCardItemId == item.Id || HasInstanceFlag(item, TamingMask);

    private static bool IsFailed(ItemEntity item) => HasInstanceFlag(item, FailedMask);

    /// <summary><see cref="ItemFlag.None"/> is -1: every bit of the retail set once read as such.</summary>
    private static bool HasInstanceFlag(ItemEntity item, uint mask) =>
        item.Flag != ItemFlag.None && (unchecked((uint)item.Flag) & mask) != 0;
}
