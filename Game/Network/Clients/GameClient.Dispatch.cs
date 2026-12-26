using System;
using System.Linq;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Network.Packets.Interfaces;
using Navislamia.Game.Services.AntiBot;
using Serilog.Events;

namespace Navislamia.Game.Network.Clients;

/// <summary>Which method answers each request of the client: one line of a table per id, in the order of the ids.</summary>
public partial class GameClient
{
    /// <summary>The handler of each id, null for an id nothing handles.</summary>
    private static readonly Action<GameClient, byte[]>[] Handlers = BuildHandlers();

    /// <summary>The ids declared under a <c>TM_SC_</c> name alone: no client has a reason to send them.</summary>
    private static readonly bool[] ServerPackets = BuildServerPackets();

    /// <summary>A handler closed the connection: the rest of the burst is not read.</summary>
    private bool _stopReading;

    private void Dispatch(ushort id, byte[] frame)
    {
        if (Handlers[id] is { } handle)
        {
            handle(this, frame);
        }
        else if (ServerPackets[id])
        {
            _logger.Warning("Server to client packet {id} received from {clientTag}", id, ClientTag);
        }
        else
        {
            throw new InvalidOperationException($"Unknown Packet Type {id}");
        }
    }

    private static bool[] BuildServerPackets()
    {
        var server = new bool[ushort.MaxValue + 1];
        foreach (var id in Enum.GetNames<GamePackets>().GroupBy(name => (ushort)Enum.Parse<GamePackets>(name))
                     .Where(names => names.All(name => name.StartsWith("TM_SC_", StringComparison.Ordinal))))
        {
            server[id.Key] = true;
        }

        return server;
    }

    private static Action<GameClient, byte[]>[] BuildHandlers()
    {
        var handlers = new Action<GameClient, byte[]>[ushort.MaxValue + 1];

        OnStruct<TS_CS_LOGIN>(GamePackets.TM_CS_LOGIN);
        On(GamePackets.TM_TIMESYNC, (c, f) => c.HandleTimeSync(f));
        On(GamePackets.TM_CS_MOVE_REQUEST, (c, f) => c.HandleMoveRequest(f));
        On(GamePackets.TM_CS_REGION_UPDATE, (c, f) => c.HandleRegionUpdate(f));
        On(GamePackets.TM_CS_ENTER_EVENT_AREA,
            (c, f) => c._services.EventAreaService.HandlePacket(c, f, isEnter: true));
        On(GamePackets.TM_CS_LEAVE_EVENT_AREA,
            (c, f) => c._services.EventAreaService.HandlePacket(c, f, isEnter: false));
        On(GamePackets.TM_CS_CHAT_REQUEST, (c, f) => c.HandleChatRequest(f));
        On(GamePackets.TM_CS_RETURN_LOBBY, (c, f) => _ = c.ReturnToLobbyAsync());
        On(GamePackets.TM_CS_REQUEST_RETURN_LOBBY, (c, _) => c.AnswerLogoutRequest((ushort)GamePackets.TM_CS_REQUEST_RETURN_LOBBY));
        On(GamePackets.TM_CS_REQUEST_LOGOUT, (c, _) => c.AnswerLogoutRequest((ushort)GamePackets.TM_CS_REQUEST_LOGOUT));
        OnStruct<TM_CS_VERSION>(GamePackets.TM_CS_VERSION);
        On(GamePackets.TM_CS_ANTI_HACK, (c, f) => c.HandleAntiHack(f));
        On(GamePackets.TM_CS_CHECK_ILLEGAL_USER, (c, f) => c.HandleCheckIllegalUser(f));
        On(GamePackets.TM_CS_XTRAP_CHECK, (c, f) => c.HandleXtrapCheck(f));
        On(GamePackets.TM_CS_REQUEST, (c, f) => c.HandleRequest(f));
        On(GamePackets.TM_CS_ATTACK_REQUEST, (c, f) => c.HandleAttackRequest(f));
        On(GamePackets.TM_CS_CANCEL_ACTION, (c, f) => c.HandleCancelAction(f));
        On(GamePackets.TM_CS_PUTON_ITEM, (c, f) => _ = c.HandlePutonItemAsync(f));
        On(GamePackets.TM_CS_PUTOFF_ITEM, (c, f) => _ = c.HandlePutoffItemAsync(f));
        On(GamePackets.TM_CS_DROP_ITEM, (c, f) => _ = c.HandleDropItemAsync(f));
        On(GamePackets.TM_CS_TAKE_ITEM, (c, f) => _ = c.HandleTakeItemAsync(f));
        On(GamePackets.TM_CS_ERASE_ITEM, (c, f) => _ = c.HandleEraseItemAsync(f));
        On(GamePackets.TM_CS_STORAGE, (c, f) => _ = c.HandleStorageAsync(f));
        On(GamePackets.TM_CS_PUTON_CARD, (c, f) => _ = c.HandlePutonCardAsync(f));
        On(GamePackets.TM_CS_PUTOFF_CARD, (c, f) => _ = c.HandlePutoffCardAsync(f));
        On(GamePackets.TM_CS_CHANGE_ITEM_POSITION, (c, f) => _ = c.HandleChangeItemPositionAsync(f));
        On(GamePackets.TM_CS_ARRANGE_ITEM, (c, f) => _ = c.HandleArrangeItemAsync(f));
        On(GamePackets.TM_CS_HIDE_EQUIP_INFO, (c, f) => _ = c.HandleHideEquipInfoAsync(f));
        On(GamePackets.TM_CS_SWAP_EQUIP, (c, f) => _ = c._services.EquipmentService?.SwapAsync(c));
        On(GamePackets.TM_CS_BUY_ITEM, (c, f) => _ = c.HandleBuyItemAsync(f));
        On(GamePackets.TM_CS_SELL_ITEM, (c, f) => _ = c.HandleSellItemAsync(f));
        On(GamePackets.TM_CS_USE_ITEM, (c, f) => _ = c.HandleUseItemAsync(f));
        On(GamePackets.TM_CS_MIX, (c, f) => c.HandleMix(f));
        On(GamePackets.TM_CS_DONATE_ITEM, (c, f) => _ = c.HandleDonateItemAsync(f));
        On(GamePackets.TM_CS_DONATE_REWARD, (c, f) => c.HandleDonateReward(f));
        On(GamePackets.TM_CS_SOULSTONE_CRAFT, (c, f) => _ = c._services.SoulstoneCraftService.HandleAsync(c, f));
        On(GamePackets.TM_CS_REPAIR_SOULSTONE, (c, f) => _ = c._services.SoulstoneCraftService.RepairAsync(c, f));
        On(GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY,
            (c, f) => _ = c._services.CraftingSocleService.HandleAsync(c, (ushort)GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY, f));
        On(GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY_TO_EQUIPMENT,
            (c, f) => _ = c._services.CraftingSocleService.HandleAsync(c, (ushort)GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY_TO_EQUIPMENT, f));
        On(GamePackets.TM_TRADE, (c, f) => _ = c.HandleTradeAsync(f));
        On(GamePackets.TM_CS_PUTON_ITEM_SET, (c, f) => _ = c.HandlePutonItemSetAsync(f));
        On(GamePackets.TM_CS_BIND_SKILLCARD, (c, f) => _ = c.HandleBindSkillCardAsync(f));
        On(GamePackets.TM_CS_UNBIND_SKILLCARD, (c, f) => _ = c.HandleUnbindSkillCardAsync(f));
        On(GamePackets.TM_EQUIP_SUMMON, (c, f) => c.HandleEquipSummon(f));
        On(GamePackets.TM_CS_SUMMON, (c, f) => c.HandleSummon(f));
        On(GamePackets.TM_CS_CHANGE_SUMMON_NAME, (c, f) => c.HandleChangeSummonName(f));
        On(GamePackets.TM_CS_GET_SUMMON_SETUP_INFO, (c, f) => c.HandleGetSummonSetupInfo(f));
        On(GamePackets.TM_CS_SET_PET_NAME, (c, f) => c.HandleSetPetName(f));
        On(GamePackets.TM_CS_SET_PET_FILTER, (c, f) => c.HandleSetPetFilter(f));
        On(GamePackets.TM_CS_SKILL, (c, f) => c.HandleSkill(f));
        On(GamePackets.TM_CS_LEARN_SKILL, (c, f) => _ = c.HandleLearnSkillAsync(f));
        On(GamePackets.TM_CS_REQUEST_REMOVE_STATE, (c, f) => c.HandleRemoveState(f));
        On(GamePackets.TM_CS_JOB_LEVEL_UP, (c, f) => c.HandleJobLevelUp(f));
        On(GamePackets.TM_CS_SUMMON_CARD_SKILL_LIST, (c, f) => c.HandleSummonCardSkillList(f));
        On(GamePackets.TM_CS_SET_PROPERTY, (c, f) => c.HandleSetProperty(f));
        On(GamePackets.TM_CS_TARGETING, (c, f) => c.HandleTargeting(f));
        On(GamePackets.TM_CS_RESURRECTION, (c, f) => c.HandleResurrection(f));
        On(GamePackets.TM_CS_GET_REGION_INFO, (c, f) => c.HandleGetRegionInfo(f));
        On(GamePackets.TM_CS_DROP_QUEST, (c, f) => _ = c.HandleDropQuestAsync(f));
        On(GamePackets.TM_CS_QUEST_INFO, (c, f) => c.HandleQuestInfo(f));
        On(GamePackets.TM_CS_END_QUEST, (c, f) => _ = c.HandleEndQuestAsync(f));
        On(GamePackets.TM_CS_START_BOOTH, (c, f) => c.HandleStartBooth(f));
        On(GamePackets.TM_CS_STOP_BOOTH, (c, f) => c.HandleStopBooth(f));
        On(GamePackets.TM_CS_WATCH_BOOTH,
            (c, f) => _ = c._services.BoothWatchService.HandleWatchAsync(c, f, c._networkService.AuthorizedGameClients.Values));
        On(GamePackets.TM_CS_STOP_WATCH_BOOTH, (c, f) => c._services.BoothWatchService.HandleStopWatch(c, f));
        On(GamePackets.TM_CS_BUY_FROM_BOOTH, (c, f) => _ = c._services.BoothTradeService.HandleBuyAsync(c, f));
        On(GamePackets.TM_CS_SELL_TO_BOOTH, (c, f) => _ = c._services.BoothTradeService.HandleSellAsync(c, f));
        On(GamePackets.TM_CS_GET_BOOTHS_NAME, (c, f) => c._services.BoothTradeService.HandleGetBoothsName(c, f));
        On(GamePackets.TM_CS_CHECK_BOOTH_STARTABLE, (c, f) => c.HandleCheckBoothStartable(f));
        On(GamePackets.TM_CS_TURN_ON_PK_MODE, (c, f) => c.HandleTurnOnPkMode(f));
        On(GamePackets.TM_CS_TURN_OFF_PK_MODE, (c, f) => c.HandleTurnOffPkMode(f));
        On(GamePackets.TM_CS_CHANGE_LOCATION, (c, f) => c.HandleChangeLocation(f));
        On(GamePackets.TM_CS_GET_WEATHER_INFO, (c, f) => c.HandleGetWeatherInfo(f));
        On(GamePackets.TM_CS_GAME_TIME, (c, _) => c.SendGameTime());
        On(GamePackets.TM_CS_EMOTION, (c, f) => c.HandleEmotion(f));
        On(GamePackets.TM_CS_AUCTION_SEARCH, (c, f) => c.HandleAuctionSearch(f));
        On(GamePackets.TM_CS_AUCTION_SELLING_LIST, (c, f) => c.HandleAuctionSellingList(f));
        On(GamePackets.TM_CS_AUCTION_BIDDED_LIST, (c, f) => c.HandleAuctionBiddedList(f));
        On(GamePackets.TM_CS_AUCTION_BID, (c, f) => c.HandleAuctionBid(f));
        On(GamePackets.TM_CS_AUCTION_INSTANT_PURCHASE, (c, f) => c.HandleAuctionInstantPurchase(f));
        On(GamePackets.TM_CS_AUCTION_REGISTER, (c, f) => c.HandleAuctionRegister(f));
        On(GamePackets.TM_CS_AUCTION_CANCEL, (c, f) => c.HandleAuctionCancel(f));
        On(GamePackets.TM_CS_ITEM_KEEPING_LIST, (c, f) => c.HandleItemKeeping(f, take: false));
        On(GamePackets.TM_CS_ITEM_KEEPING_TAKE, (c, f) => c.HandleItemKeeping(f, take: true));
        OnStruct<TS_CS_CHARACTER_LIST>(GamePackets.TM_CS_CHARACTER_LIST);
        OnStruct<TS_CS_CREATE_CHARACTER>(GamePackets.TM_CS_CREATE_CHARACTER);
        OnStruct<TS_CS_DELETE_CHARACTER>(GamePackets.TM_CS_DELETE_CHARACTER);
        OnStruct<TM_CS_ACCOUNT_WITH_AUTH>(GamePackets.TM_CS_ACCOUNT_WITH_AUTH);
        OnStruct<TS_CS_CHECK_CHARACTER_NAME>(GamePackets.TM_CS_CHECK_CHARACTER_NAME);
        On(GamePackets.TM_CS_DIALOG, (c, f) => c._services.NpcDialogService.Select(c, f));
        On(GamePackets.TM_CS_CONTACT, (c, f) => c._services.NpcDialogService.Contact(c, f));
        On(GamePackets.TM_CS_HUNTAHOLIC_INSTANCE_LIST, (c, f) => c.HandleHuntaholicInstanceList(f));
        On(GamePackets.TM_CS_HUNTAHOLIC_CREATE_INSTANCE, (c, f) => c.HandleHuntaholicCreateInstance(f));
        On(GamePackets.TM_CS_HUNTAHOLIC_JOIN_INSTANCE, (c, f) => c.HandleHuntaholicJoinInstance(f));
        On(GamePackets.TM_CS_HUNTAHOLIC_LEAVE_INSTANCE, (c, f) => c.HandleHuntaholicLeaveInstance(f));
        On(GamePackets.TM_CS_HUNTAHOLIC_LEAVE_LOBBY, (c, f) => c.HandleHuntaholicLeaveLobby(f));
        On(GamePackets.TM_CS_HUNTAHOLIC_BEGIN_HUNTING, (c, f) => c.HandleHuntaholicBeginHunting(f));
        On(GamePackets.TM_CS_INSTANCE_GAME_ENTER, (c, f) => c.HandleInstanceGameEnter(f));
        On(GamePackets.TM_CS_INSTANCE_GAME_EXIT, (c, f) => c.HandleInstanceGameExit(f));
        On(GamePackets.TM_CS_INSTANCE_GAME_SCORE_REQUEST, (c, f) => _ = c.HandleInstanceGameScoreRequestAsync(f));
        On(GamePackets.TM_CS_COMPETE_REQUEST, (c, f) => c.HandleCompeteRequest(f));
        On(GamePackets.TM_CS_COMPETE_ANSWER, (c, f) => c.HandleCompeteAnswer(f));
        On(GamePackets.TM_CS_RANKING_TOP_RECORD, (c, f) => c.HandleRankingTopRecord(f));
        On(GamePackets.TM_CS_REQUEST_FARM_INFO, (c, f) => _ = c.InFarmAsync(c.HandleRequestFarmInfoAsync, f));
        On(GamePackets.TM_CS_FOSTER_CREATURE, (c, f) => _ = c.InFarmAsync(c.HandleFosterCreatureAsync, f));
        On(GamePackets.TM_CS_RETRIEVE_CREATURE, (c, f) => _ = c.InFarmAsync(c.HandleRetrieveCreatureAsync, f));
        On(GamePackets.TM_CS_NURSE_CREATURE, (c, f) => _ = c.InFarmAsync(c.HandleNurseCreatureAsync, f));
        On(GamePackets.TM_CS_REQUEST_FARM_MARKET, (c, f) => c.HandleRequestFarmMarket(f));
        OnStruct<TS_CS_REPORT>(GamePackets.TM_CS_REPORT);
        On(GamePackets.TM_CS_OPEN_ITEM_SHOP, (c, _) => c.HandleOpenItemShop());
        On(GamePackets.TM_CS_TAKEOUT_COMMERCIAL_ITEM, (c, f) => c.HandleTakeoutCommercialItem(f));

        // Read, bounded and without effect: what the client reports about itself or never waits an answer for,
        // and the ids of the server's own frames that also carry another name.
        foreach (var id in new[]
                 {
                     GamePackets.TM_CS_QUERY,
                     GamePackets.TM_CS_LOGOUT,
                     GamePackets.TM_SC_SHOW_SUMMON_NAME_CHANGE,
                     GamePackets.TM_CS_SKILL_LEVEL_LIST,
                     GamePackets.TM_SC_SKILL_LEVEL_LIST,
                     GamePackets.TM_CS_UPDATE,
                     GamePackets.TM_SC_TARGET,
                     GamePackets.TM_SC_SP,
                     GamePackets.TM_CS_MONSTER_RECOGNIZE,
                     GamePackets.TM_SC_SHOW_WINDOW,
                     GamePackets.TM_SC_GENERAL_MESSAGE_BOX
                 })
        {
            On(id, (_, _) => { });
        }

        return handlers;

        void On(GamePackets id, Action<GameClient, byte[]> handler)
        {
            if (handlers[(ushort)id] is not null) throw new InvalidOperationException($"{id} has two handlers");
            handlers[(ushort)id] = handler;
        }

        // The frames read into a packed struct, for GameActions.
        void OnStruct<T>(GamePackets id) where T : new() => On(id, (c, f) => c.ExecuteStruct<T>(id, f));
    }

    private void ExecuteStruct<T>(GamePackets id, byte[] frame) where T : new()
    {
        if (frame.Length < Packet<T>.Size)
        {
            _logger.Warning("Truncated packet {id} (Length: {length}) received from {clientTag}", id, frame.Length,
                ClientTag);
            return;
        }

        IPacket message = new Packet<T>(frame);
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug("{name} ({id}) Length: {length} received from {clientTag}", message.StructName, message.Id,
                message.Length, ClientTag);
        }

        Actions.Execute(this, message);
    }

    private void Malformed(GamePackets id, byte[] frame) =>
        _logger.Warning("Malformed {id} (Length: {length}) received from {clientTag}", id, frame.Length, ClientTag);

    private void HandleChangeSummonName(byte[] frame)
    {
        if (GameActionPackets.TryReadChangeSummonName(frame, out var name))
            _ = _services.CreatureService?.ChangeNameAsync(this, name);
        else
            Malformed(GamePackets.TM_CS_CHANGE_SUMMON_NAME, frame);
    }

    /// <summary>The client never sends it at 7.3: a creature is called by casting its card. Read for the log alone.</summary>
    private void HandleSummon(byte[] frame)
    {
        if (GameActionPackets.TryReadSummon(frame, out var isSummon, out var cardHandle))
            _logger.Debug("TM_CS_SUMMON received from {clientTag}: is_summon={isSummon} card_handle={cardHandle}", ClientTag,
                isSummon, cardHandle);
        else
            Malformed(GamePackets.TM_CS_SUMMON, frame);
    }

    /// <summary>TM_CS_ANTI_HACK (54): read, bounded and ignored, like 57 and 59.</summary>
    private void HandleAntiHack(byte[] frame)
    {
        if (GameAntiHackPackets.TryReadAntiHack(frame, out var declaredLength))
            _logger.Debug("TM_CS_ANTI_HACK received from {clientTag}: nLength={nLength}", ClientTag, declaredLength);
        else
            Malformed(GamePackets.TM_CS_ANTI_HACK, frame);
    }

    private void HandleOpenItemShop()
    {
        if (_services.ItemShopService is { } shop)
            shop.OpenShop(this);
        else
            _logger.Warning("TM_CS_OPEN_ITEM_SHOP received from {clientTag}: no item shop is configured", ClientTag);
    }

    private void HandleJobLevelUp(byte[] frame)
    {
        if (frame.Length < HeaderLength + sizeof(uint))
        {
            SendResult((ushort)GamePackets.TM_CS_JOB_LEVEL_UP, (ushort)ResultCode.InvalidArgument);
            return;
        }

        _services.LevelingService.ApplyJobLevelUp(this, GameActionPackets.ReadTargetHandle(frame));
        _ = _services.QuestService?.RefreshAsync(this);
    }

    private void HandleMix(byte[] frame)
    {
        if (BotJailRules.IsForgedMix(frame) && _services.BotJailService?.Convict(this, "sent a forged mix request") == true)
        {
            SendDisconnectDesription(DisconnectType.AntiHack);
            Connection.Disconnect();
            _stopReading = true;
            return;
        }

        _ = _services.CraftingSocleService.HandleAsync(this, (ushort)GamePackets.TM_CS_MIX, frame);
    }

    private void HandleSetPetName(byte[] frame)
    {
        if (GameSummonPackets.TryReadSetPetName(frame, out var handle, out var name))
            _ = _services.PetSummonService.RenameAsync(this, handle, name);
        else
            Malformed(GamePackets.TM_CS_SET_PET_NAME, frame);
    }

    private void HandleSetPetFilter(byte[] frame)
    {
        if (GamePetPackets.TryReadSetPetFilter(frame, out var handle, out var filter))
            _services.PetSummonService.SetPickupFilter(this, handle, filter);
        else
            Malformed(GamePackets.TM_CS_SET_PET_FILTER, frame);
    }
}
