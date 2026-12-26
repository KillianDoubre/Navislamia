using System.Collections.Frozen;
using System.Linq;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Clients;

/// <summary>
/// Which requests a session may make where it stands, as the official dispatcher sorts them: the character selection
/// and the world never share a request, and a player who trades, uses its storage or keeps a booth can neither move
/// its items nor play meanwhile. The real client never sends what this refuses, so nothing is answered.
/// </summary>
public static class ClientGate
{
    /// <summary>Requests of the character selection: in the world, they would load the character again over itself.</summary>
    private static readonly FrozenSet<ushort> LobbyOnly = Set(
        GamePackets.TM_CS_LOGIN, GamePackets.TM_CS_CREATE_CHARACTER, GamePackets.TM_CS_DELETE_CHARACTER,
        GamePackets.TM_CS_CHECK_CHARACTER_NAME, GamePackets.TM_CS_ACCOUNT_WITH_AUTH);

    /// <summary>What a trade, an open storage or an open booth suspends.</summary>
    private static readonly FrozenSet<ushort> Free = Set(
        GamePackets.TM_CS_TAKEOUT_COMMERCIAL_ITEM, GamePackets.TM_CS_TURN_ON_PK_MODE, GamePackets.TM_CS_TURN_OFF_PK_MODE,
        GamePackets.TM_CS_MOVE_REQUEST, GamePackets.TM_CS_ATTACK_REQUEST, GamePackets.TM_CS_DIALOG, GamePackets.TM_CS_SKILL,
        GamePackets.TM_CS_CANCEL_ACTION, GamePackets.TM_CS_ENTER_EVENT_AREA, GamePackets.TM_CS_LEAVE_EVENT_AREA,
        GamePackets.TM_CS_DROP_ITEM, GamePackets.TM_CS_TAKE_ITEM, GamePackets.TM_CS_CONTACT, GamePackets.TM_CS_USE_ITEM,
        GamePackets.TM_CS_BUY_ITEM, GamePackets.TM_CS_SELL_ITEM, GamePackets.TM_CS_DONATE_ITEM, GamePackets.TM_CS_DONATE_REWARD,
        GamePackets.TM_CS_RANKING_TOP_RECORD, GamePackets.TM_CS_JOB_LEVEL_UP, GamePackets.TM_CS_LEARN_SKILL,
        GamePackets.TM_CS_SUMMON, GamePackets.TM_EQUIP_SUMMON, GamePackets.TM_CS_BIND_SKILLCARD, GamePackets.TM_CS_UNBIND_SKILLCARD,
        GamePackets.TM_CS_CHECK_BOOTH_STARTABLE, GamePackets.TM_CS_START_BOOTH, GamePackets.TM_CS_WATCH_BOOTH,
        GamePackets.TM_CS_STOP_WATCH_BOOTH, GamePackets.TM_CS_BUY_FROM_BOOTH, GamePackets.TM_CS_SELL_TO_BOOTH,
        GamePackets.TM_CS_SOULSTONE_CRAFT, GamePackets.TM_CS_REPAIR_SOULSTONE, GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY,
        GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY_TO_EQUIPMENT, GamePackets.TM_CS_CHANGE_SUMMON_NAME,
        GamePackets.TM_CS_GET_SUMMON_SETUP_INFO, GamePackets.TM_CS_SET_PET_NAME, GamePackets.TM_CS_REQUEST_REMOVE_STATE,
        GamePackets.TM_CS_AUCTION_SEARCH, GamePackets.TM_CS_AUCTION_SELLING_LIST, GamePackets.TM_CS_AUCTION_BIDDED_LIST,
        GamePackets.TM_CS_AUCTION_BID, GamePackets.TM_CS_AUCTION_INSTANT_PURCHASE, GamePackets.TM_CS_AUCTION_REGISTER,
        GamePackets.TM_CS_AUCTION_CANCEL, GamePackets.TM_CS_ITEM_KEEPING_LIST, GamePackets.TM_CS_ITEM_KEEPING_TAKE,
        GamePackets.TM_CS_HUNTAHOLIC_INSTANCE_LIST, GamePackets.TM_CS_HUNTAHOLIC_CREATE_INSTANCE,
        GamePackets.TM_CS_HUNTAHOLIC_JOIN_INSTANCE, GamePackets.TM_CS_HUNTAHOLIC_LEAVE_INSTANCE,
        GamePackets.TM_CS_HUNTAHOLIC_LEAVE_LOBBY, GamePackets.TM_CS_HUNTAHOLIC_BEGIN_HUNTING,
        GamePackets.TM_CS_INSTANCE_GAME_ENTER, GamePackets.TM_CS_INSTANCE_GAME_EXIT, GamePackets.TM_CS_COMPETE_REQUEST,
        GamePackets.TM_CS_COMPETE_ANSWER, GamePackets.TM_CS_REQUEST_FARM_INFO, GamePackets.TM_CS_FOSTER_CREATURE,
        GamePackets.TM_CS_RETRIEVE_CREATURE, GamePackets.TM_CS_NURSE_CREATURE, GamePackets.TM_CS_REQUEST_FARM_MARKET);

    /// <summary>Suspended by a trade and a booth, but not by the storage, whose window is used beside the bag's.</summary>
    private static readonly FrozenSet<ushort> FreeOrInStorage = Set(
        GamePackets.TM_CS_PUTON_ITEM_SET, GamePackets.TM_CS_PUTON_ITEM, GamePackets.TM_CS_PUTOFF_ITEM, GamePackets.TM_CS_SWAP_EQUIP,
        GamePackets.TM_CS_PUTON_CARD, GamePackets.TM_CS_PUTOFF_CARD, GamePackets.TM_CS_ERASE_ITEM, GamePackets.TM_CS_MIX);

    /// <summary>Open to a trade and the storage, not to a booth.</summary>
    private static readonly FrozenSet<ushort> NotInBooth = Set(GamePackets.TM_CS_STORAGE, GamePackets.TM_TRADE);

    /// <summary>
    /// <c>IsActable</c>/<c>IsItemWearable</c>: what a player who is dead, stunned, frozen or terrified may not do. The
    /// merchants are the server's own addition: the official lets a dead player's packets trade with them.
    /// </summary>
    private static readonly FrozenSet<ushort> Acts = Set(
        GamePackets.TM_CS_PUTON_ITEM, GamePackets.TM_CS_PUTOFF_ITEM, GamePackets.TM_CS_PUTON_ITEM_SET, GamePackets.TM_CS_SWAP_EQUIP,
        GamePackets.TM_CS_PUTON_CARD, GamePackets.TM_CS_PUTOFF_CARD, GamePackets.TM_CS_DROP_ITEM, GamePackets.TM_CS_ERASE_ITEM,
        GamePackets.TM_CS_CONTACT, GamePackets.TM_CS_BUY_ITEM, GamePackets.TM_CS_SELL_ITEM);

    public static bool NeedsToAct(ushort packetId) => Acts.Contains(packetId);

    public static bool Allows(ushort packetId, bool inWorld, bool trading, bool usingStorage, bool boothOpen)
    {
        if (LobbyOnly.Contains(packetId)) return !inWorld;
        if (Free.Contains(packetId)) return !trading && !usingStorage && !boothOpen;
        if (FreeOrInStorage.Contains(packetId)) return !trading && !boothOpen;
        return !boothOpen || !NotInBooth.Contains(packetId);
    }

    private static FrozenSet<ushort> Set(params GamePackets[] ids) => ids.Select(id => (ushort)id).ToFrozenSet();
}
