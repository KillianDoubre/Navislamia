using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Handles <c>TM_CS_BIND_SKILLCARD</c> (284) and <c>TM_CS_UNBIND_SKILLCARD</c> (285). The character is resolved by name, as the 253 does, so
/// the reference does not carry its session guard asymmetry over. The judgement and the socket write
/// happen inside the character service's database gate; this class only turns the verdict into frames.
/// </summary>
public class SkillCardService : ISkillCardService
{
    private const ushort BindSkillCardRequestId = (ushort)GamePackets.TM_CS_BIND_SKILLCARD;
    private const ushort UnbindSkillCardRequestId = (ushort)GamePackets.TM_CS_UNBIND_SKILLCARD;

    private readonly ILogger _logger = Log.ForContext<SkillCardService>();
    private readonly ICharacterService _characterService;
    private readonly IItemGroupCatalog _itemGroupCatalog;
    private readonly IItemMatchCatalog _itemMatchCatalog;

    public SkillCardService(ICharacterService characterService, IItemGroupCatalog itemGroupCatalog,
        IItemMatchCatalog itemMatchCatalog = null)
    {
        _characterService = characterService;
        _itemGroupCatalog = itemGroupCatalog;
        _itemMatchCatalog = itemMatchCatalog;
    }

    public Task BindAsync(GameClient client, GameActionPackets.BindSkillCardRequest request) =>
        InTurnAsync(client, () => BindInTurnAsync(client, request));

    public Task UnbindAsync(GameClient client, GameActionPackets.UnbindSkillCardRequest request) =>
        InTurnAsync(client, () => UnbindInTurnAsync(client, request));

    /// <summary>
    /// What the session holds follows what was saved: a bind and an unbind sent together would otherwise finish in the
    /// other order and leave the skill strengthened by a card that is loose again, free to be sold.
    /// </summary>
    private static async Task InTurnAsync(GameClient client, Func<Task> operation)
    {
        var turn = client.ConnectionInfo.SkillCardLock;
        await turn.WaitAsync();
        try
        {
            await operation();
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task BindInTurnAsync(GameClient client, GameActionPackets.BindSkillCardRequest request)
    {
        var info = client.ConnectionInfo;
        var bearer = info.CharacterHandle;
        var itemValue = unchecked((int)request.ItemHandle);
        SkillCardBindAttempt result;

        try
        {
            result = await _characterService.BindSkillCardAsync(info.CharacterName, request.ItemHandle,
                request.TargetHandle, _itemGroupCatalog);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not bind skill card {itemHandle} for {clientTag}", request.ItemHandle,
                client.ClientTag);
            client.SendResult(BindSkillCardRequestId, (ushort)ResultCode.DBError, itemValue);
            return;
        }

        switch (result.Outcome)
        {
            case SkillCardBindOutcome.NotFound:
                client.SendResult(BindSkillCardRequestId, (ushort)ResultCode.NotExist, itemValue);
                return;
            case SkillCardBindOutcome.NotActable:
                client.SendResult(BindSkillCardRequestId, (ushort)ResultCode.NotActable,
                    unchecked((int)request.TargetHandle));
                return;
            case SkillCardBindOutcome.AccessDenied:
                client.SendResult(BindSkillCardRequestId, (ushort)ResultCode.AccessDenied, itemValue);
                return;
        }

        // The only success answer: the 286 naming the bearer. NGemity sends no TS_SC_RESULT there.
        _logger.Debug("Skill card {itemHandle} bound for {clientTag}", request.ItemHandle, client.ClientTag);
        if (info.CharacterHandle != bearer) return;
        TrackBoundCard(info, result.Item);
        client.Connection.Send(GameCharacterPackets.BuildSkillCardInfo(request.ItemHandle, bearer));
        if (result.Rest is { } rest)
        {
            client.Connection.Send(GameCharacterPackets.BuildUpdateItemCount(request.ItemHandle, 1));
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { rest })) client.Connection.Send(frame);
        }
    }

    private async Task UnbindInTurnAsync(GameClient client, GameActionPackets.UnbindSkillCardRequest request)
    {
        var info = client.ConnectionInfo;
        SkillCardBindResult verdict;

        try
        {
            verdict = await _characterService.UnbindSkillCardAsync(info.CharacterName, request.ItemHandle,
                request.TargetHandle, _itemGroupCatalog);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not unbind skill card {itemHandle} for {clientTag}",
                request.ItemHandle, client.ClientTag);
            client.SendResult(UnbindSkillCardRequestId, (ushort)ResultCode.DBError,
                unchecked((int)request.ItemHandle));
            return;
        }

        if (!verdict.Succeeded)
        {
            client.SendResult(UnbindSkillCardRequestId, verdict.ResponseCode, verdict.Value);
            return;
        }

        // The only success answer: the 286 whose null target says the card left its bearer. NGemity
        // sends no TS_SC_RESULT there (Messages::SendSkillCardInfo, WorldSession.cpp:1719).
        SendFreed(client, new FreedSkillCard(request.ItemHandle, verdict.Amount, verdict.JoinedId));
    }

    /// <summary>The card left its bearer: the session forgets it, and the pile it took in goes from the bag.</summary>
    public static void SendFreed(GameClient client, FreedSkillCard card)
    {
        var info = client.ConnectionInfo;
        lock (info.BoundSkillCards) info.BoundSkillCards.Remove((uint)card.CardId);
        client.Connection.Send(GameCharacterPackets.BuildSkillCardInfo((uint)card.CardId, 0));
        if (card.JoinedId == 0) return;
        client.Connection.Send(GameCharacterPackets.BuildDestroyItem((uint)card.JoinedId));
        client.Connection.Send(GameCharacterPackets.BuildUpdateItemCount((uint)card.CardId, card.Amount));
    }

    public void SendBoundSkillCards(GameClient client, uint characterHandle, IEnumerable<ItemEntity> items)
    {
        if (items is null || characterHandle == 0) return;
        var info = client.ConnectionInfo;
        lock (info.BoundSkillCards) info.BoundSkillCards.Clear();
        foreach (var item in items)
        {
            if (item.WearInfo != ItemWearType.None || !SkillCardBindRules.IsBound(item)) continue;
            if (_itemGroupCatalog.TryGetGroup(item.ItemResourceId, out var group) && group == ItemGroup.Skillcard)
            {
                TrackBoundCard(info, item);
                client.Connection.Send(GameCharacterPackets.BuildSkillCardInfo((uint)item.Id, characterHandle));
            }
        }
    }

    private void TrackBoundCard(ConnectionInfo info, ItemEntity item)
    {
        if (item is null || _itemMatchCatalog is null) return;
        if (_itemMatchCatalog.TryGetFields(item.ItemResourceId, out var fields) && fields.SkillId > 0)
        {
            lock (info.BoundSkillCards)
            {
                info.BoundSkillCards[(uint)item.Id] = ((int)fields.SkillId, Math.Max(1, (int)item.Enhance));
            }
        }
    }
}
