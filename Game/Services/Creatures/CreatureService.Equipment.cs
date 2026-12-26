using System;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Creatures;

/// <summary>What a summon wears.</summary>
public sealed partial class CreatureService
{
    // ---- equipment ----------------------------------------------------------------------------------------------

    private const ushort PutOnRequestId = (ushort)GamePackets.TM_CS_PUTON_ITEM;
    private const ushort PutOffRequestId = (ushort)GamePackets.TM_CS_PUTOFF_ITEM;

    private CreatureCard SummonOf(ConnectionInfo info, uint summonHandle)
    {
        lock (info.SummonLock)
        {
            return info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle && c.HasSummon);
        }
    }

    public async Task EquipItemAsync(GameClient client, GameActionPackets.PutonItemRequest request)
    {
        var info = client.ConnectionInfo;
        var card = SummonOf(info, request.TargetHandle);
        if (card is null)
        {
            client.SendResult(PutOnRequestId, (ushort)ResultCode.AccessDenied, 0);
            return;
        }

        if (info.CharacterHp <= 0 || _wearCatalog is null)
        {
            client.SendResult(PutOnRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        ItemEntity item;
        try
        {
            item = await _characters.GetItemByHandleAsync(info.CharacterName, request.ItemHandle);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read item {itemHandle} for {clientTag}", request.ItemHandle, client.ClientTag);
            client.SendResult(PutOnRequestId, (ushort)ResultCode.DBError, 0);
            return;
        }

        if (item is null)
        {
            client.SendResult(PutOnRequestId, (ushort)ResultCode.NotExist, 0);
            return;
        }

        // StructSummon::TranslateWearPosition: a card-form item, wearable, at the summon's level.
        if (!SummonWearRules.IsCardForm(item.Flag) || !_wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields)
            || !ItemWearRules.IsWearAllowed(fields, card.Level))
        {
            client.SendResult(PutOnRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        ItemMatchFields match = default;
        var group = _itemMatch is not null && _itemMatch.TryGetFields(item.ItemResourceId, out match)
            ? match.Group : ItemGroup.Etc;
        if (!SummonWearRules.FitsFamily(group, match.Mix?.SummonId ?? 0, _catalog.TamingCodeOf(card.SummonCode)))
        {
            client.SendResult(PutOnRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        var slots = _catalog.Enhance(card.Enhance).SlotAmount;
        SummonEquipResult result;
        try
        {
            result = await _characters.EquipSummonItemAsync(info.CharacterName, request.ItemHandle, card.SummonId,
                (_, worn) => SummonWearRules.Resolve(request.Position, group, worn.Select(entry =>
                    new SummonWearRules.Worn((int)entry.WearInfo, GroupOf(entry.ItemResourceId))).ToArray(), slots));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not equip item {itemHandle} on summon {summonHandle} for {clientTag}",
                request.ItemHandle, request.TargetHandle, client.ClientTag);
            client.SendResult(PutOnRequestId, (ushort)ResultCode.DBError, 0);
            return;
        }

        if (result.Code != ResultCode.Success)
        {
            client.SendResult(PutOnRequestId, (ushort)result.Code, 0);
            return;
        }

        lock (info.SummonLock)
        {
            if (result.Displaced is { } displaced)
            {
                card.Equipment.RemoveAll(worn => worn.ItemId == displaced.Id);
            }

            card.Equipment.Add(SummonWornItem.From(result.Equipped, EtherealWearRules.Exhausted(result.Equipped, _itemMatch)));
        }

        // putoffItem then putonItem: the 287 of each item, on the summon's handle.
        if (result.Displaced is { } off)
        {
            SendSummonItemWear(client, card, off);
        }

        SendSummonItemWear(client, card, result.Equipped);
        RefreshEquippedSummon(client, card);
        client.SendResult(PutOnRequestId, (ushort)ResultCode.Success, 0);
    }

    public async Task UnequipItemAsync(GameClient client, GameActionPackets.PutoffItemRequest request)
    {
        var info = client.ConnectionInfo;
        var card = SummonOf(info, request.TargetHandle);
        if (card is null)
        {
            client.SendResult(PutOffRequestId, (ushort)ResultCode.AccessDenied, 0);
            return;
        }

        bool takenOff;
        try
        {
            takenOff = await TakeOffAsync(client, card, request.Position);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not take off slot {slot} of summon {summonHandle} for {clientTag}",
                request.Position, request.TargetHandle, client.ClientTag);
            client.SendResult(PutOffRequestId, (ushort)ResultCode.DBError, 0);
            return;
        }

        client.SendResult(PutOffRequestId, (ushort)(takenOff ? ResultCode.Success : ResultCode.NotExist), 0);
    }

    private async Task<bool> TakeOffAsync(GameClient client, CreatureCard card, int slot)
    {
        var info = client.ConnectionInfo;
        var item = await _characters.UnequipSummonItemAsync(info.CharacterName, card.SummonId, slot);
        if (item is null)
        {
            return false;
        }

        lock (info.SummonLock)
        {
            card.Equipment.RemoveAll(worn => worn.ItemId == item.Id);
        }

        SendSummonItemWear(client, card, item);
        RefreshEquippedSummon(client, card);
        return true;
    }

    public async Task ReleaseItemAsync(GameClient client, ItemEntity item)
    {
        var info = client.ConnectionInfo;
        CreatureCard wearer = null, itself = null;
        lock (info.SummonLock)
        {
            if (item.EquippedBySummonId is { } summonId)
            {
                wearer = info.CreatureCards.Values.FirstOrDefault(card => card.HasSummon && card.SummonId == summonId);
            }

            if (info.CreatureCards.TryGetValue(item.Id, out var card) && card.HasSummon) itself = card;
        }

        if (wearer is not null)
        {
            await TakeOffAsync(client, wearer, (int)item.WearInfo);
        }

        if (itself is null) return;
        foreach (var worn in (await _characters.GetSummonEquipmentAsync(info.CharacterName))
                 .Where(worn => SummonWearRules.IsWornBy(worn, itself.SummonId)))
        {
            await TakeOffAsync(client, itself, (int)worn.WearInfo);
        }
    }

    private int GroupOf(long resourceId) =>
        _itemMatch is not null && _itemMatch.TryGetFields(resourceId, out var fields) ? (int)fields.Group : 0;

    /// <summary>
    /// <c>SendItemWearInfoMessage(master, summon, item)</c>: the 287 of a summon's item. Always carries
    /// <see cref="CreatureCard.SummonHandle"/> even when <see cref="ItemWearType.None"/> (-1), because the
    /// Epic 7.3 client looks up the summon by <c>target_handle</c> to clear its worn slot on put-off.
    /// </summary>
    private static void SendSummonItemWear(GameClient client, CreatureCard card, ItemEntity item) =>
        client.Connection.Send(GameCharacterPackets.BuildItemWearInfo((uint)item.Id, (short)item.WearInfo,
            card.SummonHandle, (int)item.Enhance, (byte)item.ElementalEffectType));

    /// <summary>The summon's stats after a put-on or put-off: both stat packets on its handle.</summary>
    private void RefreshEquippedSummon(GameClient client, CreatureCard card)
    {
        if (!_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return;
        }

        RefreshSummonStats(client, card, resource);
        var byItem = new StatBlock();
        var effects = ItemEffectsOf(client.ConnectionInfo, card);
        if (effects.Length > 0)
        {
            StatCalculator.ApplyEffects(byItem, effects);
        }

        client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, byItem, StatInfoType.ByItem));
    }
}
