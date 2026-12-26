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
/// Buys one validated catalogue line: <c>TM_CS_BUY_ITEM</c> (251). Reference chain: the client's shop
/// window sends one 251 per line, <c>onBuyItem</c> resolves the last contact's market and the line
/// (<c>WorldSession.cpp:733-749</c>), debits the gold for the whole amount
/// (<c>::ChangeGold</c>, <c>:771-779</c>) before adding the item and echoing the transaction
/// (<c>Messages::SendResult</c> then <c>Messages::SendNpcTradeInfo</c>, <c>:804-812</c>).
/// <para>
/// The weight is judged by <c>ICarriedWeightService</c>, and the limits from what 250 announced: a purchase cannot
/// buy a line the client never saw.
/// </para>
/// </summary>
public class MarketTradeService : IMarketTradeService
{
    private const ushort BuyItemId = (ushort)GamePackets.TM_CS_BUY_ITEM;

    private readonly ILogger _logger = Log.ForContext<MarketTradeService>();

    private readonly IMarketCatalog _catalog;
    private readonly ICharacterService _characterService;

    private readonly Weight.ICarriedWeightService _weights;
    private readonly IItemUseCatalog _useCatalog;

    public MarketTradeService(IMarketCatalog catalog, ICharacterService characterService,
        Weight.ICarriedWeightService weights = null, IItemUseCatalog useCatalog = null)
    {
        _useCatalog = useCatalog;
        _weights = weights;
        _catalog = catalog;
        _characterService = characterService;
    }

    public async Task BuyAsync(GameClient client, int itemCode, ushort buyCount)
    {
        var info = client.ConnectionInfo;
        using var settlement = info.Settle();
        if (settlement is null) return;

        // A zero count is refused before the market is even looked at (WorldSession.cpp:735-738); it would
        // otherwise reach the bag as one unit, the add being clamped to at least one.
        if (buyCount == 0)
        {
            client.SendResult(BuyItemId, (ushort)ResultCode.Unknown, 0);
            return;
        }

        // Where the frame was sent from: the market of the dialog that is still open. The reference
        // resolves it through its last contact and refuses with 7 when the name resolves to nothing
        // (:733, :740-744); here a dialog that ended (or moved on) has already dropped the market name
        // (ConnectionInfo.ClearNpcDialog), so a closed window cannot sell.
        var marketName = info.OpenMarketName;
        var merchantHandle = info.NpcDialogHandle;

        if ((merchantHandle == 0 && !info.CarriesMarket) || string.IsNullOrEmpty(marketName)
            || !_catalog.TryGetMarket(marketName, out var lines))
        {
            _logger.Debug(
                "Refused a purchase of item {code} for {clientTag}: no open market (dialog {handle}, market '{market}')",
                itemCode, client.ClientTag, merchantHandle, marketName);
            client.SendResult(BuyItemId, (ushort)ResultCode.Unknown, 0);
            return;
        }

        // The line: the first catalogue entry carrying the code the client asked for. The reference scans
        // the whole catalogue without breaking and buys on every match (:749-814), a quirk of a table that
        // is expected to hold one row per (market, item): one 251 is one purchase here, so the first match
        // wins.
        if (!TryFindLine(lines, itemCode, out var line))
        {
            // A line the open market does not carry earns no answer at all: the reference's loop simply
            // ends with nothing sent (:749-814). Nothing was bought and nothing is owed.
            _logger.Debug("Item {code} is not on market {market}: no answer sent to {clientTag}",
                itemCode, marketName, client.ClientTag);
            return;
        }

        // onBuyItem: an item without FLAG_JOIN is bought one at a time, whatever the count asked. A bag row is one item
        // then: five swords on one row would be worn, enhanced and sold as a single one.
        if (_useCatalog is not null && !ItemObtainedNotice.IsJoinable(_useCatalog.UseFlags(itemCode), ItemFlag.None))
        {
            buyCount = 1;
        }

        // The whole price of the transaction: the catalogue holds the absolute price, and the client buys
        // buy_count units of it, paid in gold and, on a HuntaHolic market, in points too (official
        // onBuyItem, GameMessage.cpp: the gold is judged first, then the points, then the weight).
        var total = buyCount * line.Price;
        var points = (long)buyCount * line.HuntaholicPoint;

        if (info.CharacterGold < total)
        {
            client.SendResult(BuyItemId, (ushort)ResultCode.NotEnoughMoney, 0);
            return;
        }

        if (info.HuntaholicPoint < points)
        {
            client.SendResult(BuyItemId, (ushort)ResultCode.NotEnoughHuntaholicPoint, 0);
            return;
        }

        // onBuyItem (NGemity WorldSession.cpp:769-771): what the bag has left must hold the purchase.
        if (_weights is not null && !_weights.CanCarry(info, itemCode, buyCount))
        {
            client.SendResult(BuyItemId, (ushort)ResultCode.TooHeavy, itemCode);
            return;
        }

        // The check and the debit are one step under GoldLock: a kill reward, a booth trade or a second
        // 251 can change the balance from another thread, and a read-then-write would lose one of them.
        var debit = info.TryDebitGoldAndHuntaholicPoint(total, points);
        if (debit != ResultCode.Success)
        {
            client.SendResult(BuyItemId, (ushort)debit, 0);
            return;
        }

        client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
        if (points > 0)
        {
            client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "huntaholicpoint", info.HuntaholicPoint));
        }

        ItemEntity item;

        try
        {
            var deal = await _characterService.DealAsync(info.CharacterName, new ItemDeal
            {
                Given = new[] { new ItemGrant(itemCode, buyCount) },
                Purse = () => new Purse(info.CharacterGold, info.HuntaholicPoint)
            });
            item = deal.Done ? deal.Given[0] : null;
        }
        catch (Exception exception)
        {
            _logger.Error(exception,
                "Could not add the bought item {code} to {character}: the gold and points are credited back",
                itemCode, info.CharacterName);
            item = null;
        }

        if (item is null)
        {
            // The only write of the gesture failed or found no character: nothing was bought, so the
            // debit is undone and the client is refused instead of paying for an item it never got. 8 is
            // the depot's own code for a failed write (ItemUseService), the reference having no store of
            // its own to fail on.
            var refunded = info.AddGold(total);
            client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(refunded, info.CharacterChaos));
            if (points > 0)
            {
                client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "huntaholicpoint",
                    info.AddHuntaholicPoint(points)));
            }
            client.SendResult(BuyItemId, (ushort)ResultCode.DBError, 0);

            _logger.Warning("Purchase of item {code} for {character} was refused: the item was not added",
                itemCode, info.CharacterName);
            return;
        }

        // The gold update went out first, so what follows is the acknowledgement naming the bought item
        // and then the transaction echo carrying the whole amount and the merchant it was paid to
        // (:804-812). The line's announced huntaholic point is echoed as it was sent in the window it
        // came from.
        // The bought stack reaches the bag through the ordinary inventory frame, as /item and the
        // commercial takeout do: without it the item only shows after the next world entry.
        foreach (var packet in GameCharacterPackets.BuildInventory(new[] { item }))
        {
            client.Connection.Send(packet);
        }

        client.SendResult(BuyItemId, (ushort)ResultCode.Success, itemCode);
        client.Connection.Send(GameTradePackets.BuildNpcTradeInfo(false, itemCode, buyCount, total,
            line.HuntaholicPoint, merchantHandle));

        _logger.Debug("{clientTag} bought {count} × item {code} on market {market} for {total} gold and {points} points",
            client.ClientTag, buyCount, itemCode, marketName, total, points);
    }

    private static bool TryFindLine(IReadOnlyList<MarketLine> lines, int itemCode, out MarketLine line)
    {
        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].Code != itemCode)
            {
                continue;
            }

            line = lines[index];
            return true;
        }

        line = default;
        return false;
    }
}
