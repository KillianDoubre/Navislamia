using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Trade;

/// <summary>
/// The trade between two players, <c>TS_TRADE</c> (280) in both directions. The rules are the official server's
/// (<c>onTrade</c> and its <c>onRequestTrade</c>…<c>onModifyCount</c>, <c>CaptainHerlockServer.exe</c> of the
/// Epic 7 Part 4 dump);
/// </summary>
public interface IPlayerTradeService
{
    Task HandleAsync(GameClient client, PlayerTradePackets.TradeRequest request);

    /// <summary>Leaving the world ends any trade: the partner's window closes (<c>TM_CANCEL_TRADE</c>).</summary>
    void CancelFor(GameClient client);
}

public sealed class PlayerTradeService : IPlayerTradeService
{
    private const ushort TradeId = (ushort)GamePackets.TM_TRADE;

    private readonly ILogger _logger = Log.ForContext<PlayerTradeService>();
    private readonly ICharacterService _characters;
    private readonly IPlayerVisibilityService _players;
    private readonly Weight.ICarriedWeightService _weights;
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<uint, TradeSide> _trades = new();
    private readonly HashSet<(uint From, uint To)> _requests = new();

    private readonly ItemRights _rights;

    public PlayerTradeService(ICharacterService characters, IPlayerVisibilityService players,
        Weight.ICarriedWeightService weights = null, ItemRights rights = null)
    {
        _rights = rights ?? ItemRights.SessionOnly;
        _weights = weights;
        _characters = characters;
        _players = players;
    }

    public async Task HandleAsync(GameClient client, PlayerTradePackets.TradeRequest request)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0 || IsSettling(info.CharacterHandle))
        {
            return;
        }

        // onTrade: naming oneself ends whatever trade is open.
        if (request.TargetPlayer == info.CharacterHandle)
        {
            CancelFor(client);
            return;
        }

        if (request.Mode is not (TradeMode.Request or TradeMode.Accept or TradeMode.Reject or TradeMode.Cancel) && PartedWays(client))
        {
            client.SendResult(TradeId, (ushort)ResultCode.TooFar);
            return;
        }

        switch (request.Mode)
        {
            case TradeMode.Request:
                Request(client, request.TargetPlayer);
                break;
            case TradeMode.Accept:
                Accept(client, request.TargetPlayer);
                break;
            case TradeMode.Cancel:
                CancelFor(client);
                break;
            case TradeMode.Reject:
                Reject(client, request.TargetPlayer);
                break;
            case TradeMode.AddItem:
            case TradeMode.ModifyCount:
                await OfferItemAsync(client, request);
                break;
            case TradeMode.RemoveItem:
                await RemoveItemAsync(client, request);
                break;
            case TradeMode.AddGold:
                AddGold(client, request.Count);
                break;
            case TradeMode.Freeze:
                Freeze(client);
                break;
            case TradeMode.Confirm:
                await ConfirmAsync(client);
                break;
        }
    }

    /// <summary>
    /// Both sides confirmed and the exchange is being written: nothing asked now changes it. A cancel would open the bags
    /// again meanwhile, and what is exchanged could be dropped first.
    /// </summary>
    private bool IsSettling(uint handle)
    {
        lock (_gate) return _trades.TryGetValue(handle, out var side) && side.Processing;
    }

    public void CancelFor(GameClient client)
    {
        lock (_gate)
        {
            var handle = client.ConnectionInfo.CharacterHandle;
            _requests.RemoveWhere(pair => pair.From == handle || pair.To == handle);
            if (!_trades.TryGetValue(handle, out var side))
            {
                return;
            }

            End(side, notify: true);
        }
    }

    /// <summary>Every step asks for the partner to be there still: a trade does not survive a warp or a walk away.</summary>
    private bool PartedWays(GameClient client)
    {
        lock (_gate)
        {
            if (!_trades.TryGetValue(client.ConnectionInfo.CharacterHandle, out var side) || side.Processing
                || AreClose(client.ConnectionInfo, side.Partner.Client.ConnectionInfo))
            {
                return false;
            }

            End(side, notify: true);
            return true;
        }
    }

    private static bool AreClose(ConnectionInfo one, ConnectionInfo other)
    {
        var dx = one.X - other.X;
        var dy = one.Y - other.Y;
        return one.Layer == other.Layer && dx * dx + dy * dy <= WorldVisibility.RegionSize * WorldVisibility.RegionSize;
    }

    private void Request(GameClient client, uint target)
    {
        lock (_gate)
        {
            if (!TryValidTarget(client, target, out var partner))
            {
                return;
            }

            if (_trades.ContainsKey(client.ConnectionInfo.CharacterHandle) || _trades.ContainsKey(target))
            {
                client.SendResult(TradeId, (ushort)ResultCode.AccessDenied, unchecked((int)target));
                return;
            }

            _requests.Add((client.ConnectionInfo.CharacterHandle, target));
            partner.Connection.Send(PlayerTradePackets.Build(client.ConnectionInfo.CharacterHandle, TradeMode.Request));
        }
    }

    private void Accept(GameClient client, uint target)
    {
        lock (_gate)
        {
            if (!TryValidTarget(client, target, out var partner))
            {
                return;
            }

            // Only an accept answering the partner's own request opens a trade: the official server takes
            // any accept, which lets a player open a trade window on someone who never asked.
            var me = client.ConnectionInfo.CharacterHandle;
            if (_trades.ContainsKey(me) || _trades.ContainsKey(target) || !_requests.Remove((target, me)))
            {
                client.SendResult(TradeId, (ushort)ResultCode.AccessDenied);
                return;
            }

            var mine = new TradeSide(client);
            var theirs = new TradeSide(partner);
            mine.Partner = theirs;
            theirs.Partner = mine;
            _trades[me] = mine;
            _trades[target] = theirs;
            client.ConnectionInfo.IsTrading = partner.ConnectionInfo.IsTrading = true;

            client.Connection.Send(PlayerTradePackets.Build(target, TradeMode.Begin));
            partner.Connection.Send(PlayerTradePackets.Build(me, TradeMode.Begin));
        }
    }

    private void Reject(GameClient client, uint target)
    {
        lock (_gate)
        {
            if (!TryValidTarget(client, target, out var partner))
            {
                return;
            }

            _requests.Remove((target, client.ConnectionInfo.CharacterHandle));
            partner.Connection.Send(PlayerTradePackets.Build(client.ConnectionInfo.CharacterHandle, TradeMode.Reject));
        }
    }

    /// <summary>
    /// <c>onAddItem</c> and <c>onModifyCount</c>: the item is named by its uid, the count must be positive and
    /// within the stack, the item tradable; the echo carries the item with the count traded.
    /// </summary>
    private async Task OfferItemAsync(GameClient client, PlayerTradePackets.TradeRequest request)
    {
        if (!IsOpenAndUnfrozen(client))
        {
            return;
        }

        var item = await FindItemAsync(client, request.ItemUid);
        lock (_gate)
        {
            if (!TryOpenUnfrozen(client, out var side))
            {
                return;
            }

            if (item is null || request.Count <= 0 || request.Count > item.Amount)
            {
                client.SendResult(TradeId, (ushort)ResultCode.NotExist);
                return;
            }

            if (!_rights.IsTradable(client.ConnectionInfo, item))
            {
                client.SendResult(TradeId, (ushort)ResultCode.NotActable);
                return;
            }

            var offered = side.Items.ContainsKey(item.Id);
            if (request.Mode == TradeMode.AddItem ? offered : !offered)
            {
                client.SendResult(TradeId, (ushort)ResultCode.NotExist);
                return;
            }

            side.Items[item.Id] = request.Count;
            side.Shown[item.Id] = item;
            Echo(side, request.Mode, item, request.Count);
        }
    }

    private async Task RemoveItemAsync(GameClient client, PlayerTradePackets.TradeRequest request)
    {
        if (!IsOpenAndUnfrozen(client))
        {
            return;
        }

        var item = await FindItemAsync(client, request.ItemUid);
        lock (_gate)
        {
            if (!TryOpenUnfrozen(client, out var side))
            {
                return;
            }

            if (item is null || !side.Items.Remove(item.Id))
            {
                client.SendResult(TradeId, (ushort)ResultCode.NotExist);
                return;
            }

            Echo(side, TradeMode.RemoveItem, item, request.Count);
        }
    }

    /// <summary><c>onAddGold</c>: the amount offered, never negative, never above what the player holds.</summary>
    private void AddGold(GameClient client, long gold)
    {
        lock (_gate)
        {
            if (!TryOpenUnfrozen(client, out var side))
            {
                return;
            }

            if (gold < 0 || gold > client.ConnectionInfo.CharacterGold)
            {
                client.SendResult(TradeId, (ushort)ResultCode.NotExist);
                return;
            }

            side.Gold = gold;
            Echo(side, TradeMode.AddGold, null, gold);
        }
    }

    private void Freeze(GameClient client)
    {
        lock (_gate)
        {
            if (!_trades.TryGetValue(client.ConnectionInfo.CharacterHandle, out var side))
            {
                return;
            }

            side.Frozen = true;
            Echo(side, TradeMode.Freeze, null, 0);
        }
    }

    /// <summary>
    /// <c>onConfirmTrade</c>: both windows frozen, then each side confirms; the second confirmation carries
    /// the trade out — gold under each session's lock, items and both balances in one save.
    /// </summary>
    private async Task ConfirmAsync(GameClient client)
    {
        TradeSide mine;
        lock (_gate)
        {
            if (!_trades.TryGetValue(client.ConnectionInfo.CharacterHandle, out mine))
            {
                return;
            }

            if (!mine.Frozen || !mine.Partner.Frozen)
            {
                End(mine, notify: true);
                return;
            }

            if (mine.Confirmed || mine.Processing)
            {
                return;
            }

            mine.Confirmed = true;
            Echo(mine, TradeMode.Confirm, null, 0);
            if (!mine.Partner.Confirmed)
            {
                return;
            }

            mine.Processing = mine.Partner.Processing = true;
        }

        await ProcessAsync(mine);
    }

    private async Task ProcessAsync(TradeSide first)
    {
        var second = first.Partner;
        var a = first.Client.ConnectionInfo;
        var b = second.Client.ConnectionInfo;

        // CheckTradeWeight, before the gold: what each side receives must fit in what its bag has left.
        if (_weights is not null && (!_weights.CanCarry(a, Incoming(second)) || !_weights.CanCarry(b, Incoming(first))))
        {
            lock (_gate)
            {
                End(first, notify: false);
            }

            first.Client.SendResult(TradeId, (ushort)ResultCode.TooHeavy);
            second.Client.SendResult(TradeId, (ushort)ResultCode.TooHeavy);
            return;
        }

        // TooMuchMoney names the side whose balance would overflow, to both (the official answer).
        var aOver = a.CharacterGold - first.Gold + second.Gold > BoothTradeRules.MaxGold;
        var bOver = b.CharacterGold - second.Gold + first.Gold > BoothTradeRules.MaxGold;
        if (aOver || bOver)
        {
            lock (_gate)
            {
                End(first, notify: false);
            }

            foreach (var over in new[] { (aOver, a.CharacterHandle), (bOver, b.CharacterHandle) }.Where(o => o.Item1))
            {
                first.Client.SendResult(TradeId, (ushort)ResultCode.TooMuchMoney, unchecked((int)over.CharacterHandle));
                second.Client.SendResult(TradeId, (ushort)ResultCode.TooMuchMoney, unchecked((int)over.CharacterHandle));
            }

            return;
        }

        var result = await SettleAsync(first, second);
        lock (_gate)
        {
            End(first, notify: false);
        }

        if (result is null)
        {
            first.Client.SendResult(TradeId, (ushort)ResultCode.AccessDenied);
            second.Client.SendResult(TradeId, (ushort)ResultCode.AccessDenied);
            return;
        }

        foreach (var (side, other) in new[] { (first, second), (second, first) })
        {
            side.Client.Connection.Send(PlayerTradePackets.Build(side.Client.ConnectionInfo.CharacterHandle,
                TradeMode.Process));
            side.Client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(side.Client.ConnectionInfo.CharacterGold,
                side.Client.ConnectionInfo.CharacterChaos));
        }

        SendItemFrames(first.Client, second.Client, result.FirstGave);
        SendItemFrames(second.Client, first.Client, result.SecondGave);
        _logger.Information("Trade {first} <-> {second}: {firstItems} and {secondItems} stack(s), {firstGold} and {secondGold} gold",
            a.CharacterName, b.CharacterName, result.FirstGave.Count, result.SecondGave.Count, first.Gold, second.Gold);
    }

    /// <summary>The gold first, each move judged under its session's lock, then the items; any failure undoes the gold.</summary>
    private async Task<ItemExchangeResult> SettleAsync(TradeSide first, TradeSide second)
    {
        var a = first.Client.ConnectionInfo;
        var b = second.Client.ConnectionInfo;
        using var mine = a.Settle();
        using var theirs = b.Settle();
        if (mine is null || theirs is null || !a.TryDebitGold(first.Gold))
        {
            return null;
        }

        if (!b.TryDebitGold(second.Gold))
        {
            a.AddGold(first.Gold);
            return null;
        }

        // What each side receives is only spendable once the save holds it.
        if (!a.TryExpectGold(second.Gold, BoothTradeRules.MaxGold))
        {
            a.AddGold(first.Gold);
            b.AddGold(second.Gold);
            return null;
        }

        if (!b.TryExpectGold(first.Gold, BoothTradeRules.MaxGold))
        {
            a.ForgetExpectedGold(second.Gold);
            a.AddGold(first.Gold);
            b.AddGold(second.Gold);
            return null;
        }

        ItemExchangeResult result;
        try
        {
            result = await _characters.ExchangeItemsAsync(new ItemExchange(a.CharacterName, b.CharacterName,
                Lines(first), Lines(second), a.CharacterGold + second.Gold, b.CharacterGold + first.Gold)
            {
                FirstMayGive = item => IsAsOffered(first, item),
                SecondMayGive = item => IsAsOffered(second, item)
            });
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Trade between {first} and {second} failed in the database",
                a.CharacterName, b.CharacterName);
            result = null;
        }

        if (result?.Outcome == ItemTransferOutcome.Success)
        {
            a.ReceiveExpectedGold(second.Gold);
            b.ReceiveExpectedGold(first.Gold);
            return result;
        }

        a.ForgetExpectedGold(second.Gold);
        b.ForgetExpectedGold(first.Gold);
        a.AddGold(first.Gold);
        b.AddGold(second.Gold);
        return null;
    }

    /// <summary>Still allowed to leave, and still what the other side agreed to: a craft may end after the offer.</summary>
    private bool IsAsOffered(TradeSide side, ItemEntity item) =>
        _rights.IsTradable(side.Client.ConnectionInfo, item)
        && side.Shown.TryGetValue(item.Id, out var shown) && ItemRights.IsSameMake(shown, item);

    /// <summary>What a side's offer weighs, for the other side's bag.</summary>
    private float Incoming(TradeSide giver) =>
        giver.Items.Sum(pair => _weights.WeightOf((int)(giver.Shown.GetValueOrDefault(pair.Key)?.ItemResourceId ?? 0), pair.Value));

    private static IReadOnlyList<ItemTransferLine> Lines(TradeSide side) =>
        side.Items.Select(pair => new ItemTransferLine((uint)pair.Key, pair.Value)).ToArray();

    /// <summary>The giver's stacks shrink or leave (255 or 254); the receiver's new items arrive (207).</summary>
    private static void SendItemFrames(GameClient giver, GameClient receiver, IReadOnlyList<ItemTransferred> moved)
    {
        foreach (var line in moved)
        {
            giver.Connection.Send(line.GiverRemaining == 0
                ? GameCharacterPackets.BuildDestroyItem(line.GiverHandle)
                : GameCharacterPackets.BuildUpdateItemCount(line.GiverHandle, line.GiverRemaining));
        }

        if (moved.Count > 0)
        {
            foreach (var frame in GameCharacterPackets.BuildInventory(moved.Select(line => line.Received).Distinct().ToArray()))
            {
                receiver.Connection.Send(frame);
            }
        }
    }

    /// <summary>Both windows see every change of one side, named by that side's handle.</summary>
    private static void Echo(TradeSide side, TradeMode mode, ItemEntity item, long count)
    {
        var frame = PlayerTradePackets.Build(side.Client.ConnectionInfo.CharacterHandle, mode, item, count);
        side.Partner.Client.Connection.Send(frame);
        side.Client.Connection.Send(frame);
    }

    /// <summary>
    /// <c>CancelTrade</c> on both sides; with <paramref name="notify"/> each window is told
    /// (<c>TM_CANCEL_TRADE</c> naming the partner), otherwise the trade ended on its own terms.
    /// </summary>
    private void End(TradeSide side, bool notify)
    {
        foreach (var (one, other) in new[] { (side, side.Partner), (side.Partner, side) })
        {
            _trades.Remove(one.Client.ConnectionInfo.CharacterHandle);
            one.Client.ConnectionInfo.IsTrading = false;
            if (notify)
            {
                one.Client.Connection.Send(PlayerTradePackets.Build(other.Client.ConnectionInfo.CharacterHandle,
                    TradeMode.Cancel));
            }
        }
    }

    /// <summary>
    /// The official validity check (<c>0x1401422a0</c>): the target is a player in the world, else
    /// <c>NotExist</c>; within <c>g_nRegionSize</c> in the plane, else <c>TooFar</c>.
    /// </summary>
    private bool TryValidTarget(GameClient client, uint target, out GameClient partner)
    {
        partner = _players.Registry.TryResolve(target, out var resolved)
                  && resolved.ConnectionInfo.CharacterHandle == target
            ? resolved
            : null;
        if (partner is null)
        {
            client.SendResult(TradeId, (ushort)ResultCode.NotExist);
            return false;
        }

        if (!AreClose(client.ConnectionInfo, partner.ConnectionInfo))
        {
            client.SendResult(TradeId, (ushort)ResultCode.TooFar);
            return false;
        }

        return true;
    }

    private bool IsOpenAndUnfrozen(GameClient client)
    {
        lock (_gate)
        {
            return TryOpenUnfrozen(client, out _);
        }
    }

    private bool TryOpenUnfrozen(GameClient client, out TradeSide side) =>
        _trades.TryGetValue(client.ConnectionInfo.CharacterHandle, out side) && !side.Frozen && !side.Processing;

    private async Task<ItemEntity> FindItemAsync(GameClient client, long uid)
    {
        if (uid <= 0 || uid > uint.MaxValue)
        {
            return null;
        }

        try
        {
            return await _characters.GetItemByHandleAsync(client.ConnectionInfo.CharacterName, (uint)uid);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read item {uid} for {clientTag}'s trade", uid, client.ClientTag);
            return null;
        }
    }

    private sealed class TradeSide
    {
        public TradeSide(GameClient client) => Client = client;

        public GameClient Client { get; }
        public TradeSide Partner { get; set; }
        public Dictionary<long, long> Items { get; } = new();

        /// <summary>Each offered item as the other side saw it.</summary>
        public Dictionary<long, ItemEntity> Shown { get; } = new();
        public long Gold { get; set; }
        public bool Frozen { get; set; }
        public bool Confirmed { get; set; }
        public bool Processing { get; set; }
    }
}
