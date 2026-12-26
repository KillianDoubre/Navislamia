using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// The trade half of the player booth: what other players see of a booth and what they do with it.
/// <list type="bullet">
/// <item><description>an open booth is published in the owner's status mask
/// (<see cref="CreatureStatus.PlayerSellBooth"/> or <see cref="CreatureStatus.PlayerBuyBooth"/>) to the
/// owner and to every client that sees it, and cleared the same way when it closes, when its watchers
/// also receive <c>TM_SC_BOOTH_CLOSED</c> (709);</description></item>
/// <item><description><c>TM_CS_GET_BOOTHS_NAME</c> (707) is answered with <c>TM_SC_GET_BOOTHS_NAME</c>
/// (708), the names of the named booths that are open;</description></item>
/// <item><description><c>TM_CS_BUY_FROM_BOOTH</c> (705) buys from a sell booth and
/// <c>TM_CS_SELL_TO_BOOTH</c> (706) sells to a buy booth. A trade reserves the booth's units, moves the
/// gold under each session's gold lock, then moves the items and writes both balances in one save
/// (<see cref="ICharacterService.TransferItemsAsync"/>); any failure puts everything back.</description></item>
/// </list>
/// A customer must be watching the booth (a 702 answered) to trade with it: the 7.3 client only offers
/// the trade from that window, and it keeps the customer within sight of the booth.
/// </summary>
public class BoothTradeService : IBoothTradeService
{
    private readonly ILogger _logger = Log.ForContext<BoothTradeService>();
    private readonly ICharacterService _characters;
    private readonly IPlayerVisibilityService _visibility;
    private readonly IBoothWatchService _watch;

    private readonly ItemRights _rights;
    private readonly Weight.ICarriedWeightService _weights;
    private readonly IItemUseCatalog _useFlags;
    private readonly IPkFieldService _places;

    public BoothTradeService(ICharacterService characters, IPlayerVisibilityService visibility,
        IBoothWatchService watch, ItemRights rights = null, Weight.ICarriedWeightService weights = null,
        IItemUseCatalog useFlags = null, IPkFieldService places = null)
    {
        _rights = rights ?? ItemRights.SessionOnly;
        _weights = weights;
        _useFlags = useFlags;
        _places = places;
        _characters = characters;
        _visibility = visibility;
        _watch = watch;
    }

    public async Task OpenBoothAsync(GameClient owner, StartBoothRequest request)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_START_BOOTH;
        var info = owner.ConnectionInfo;
        if (Interlocked.CompareExchange(ref info.BoothTradeInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (JudgePlace(info) is var place && place != ResultCode.Success)
            {
                owner.SendResult(requestId, (ushort)place);
                return;
            }

            var opened = CanStandAtBooth(info) && await AreDeclarableAsync(info, request);
            // Judged again: the bag was read meanwhile.
            opened = opened && CanStandAtBooth(info);
            if (!opened)
            {
                _logger.Debug("Booth of {clientTag} refused", owner.ClientTag);
                owner.SendResult(requestId, (ushort)ResultCode.NotActable);
                return;
            }

            info.OpenBooth(request);
            info.IsSitting = true;
            _logger.Debug("Booth opened by {clientTag}: type={type}, items={count}", owner.ClientTag, request.Type,
                request.Items.Length);
            PublishBoothStatus(owner);

            // The client's own booth window only starts on this success.
            owner.SendResult(requestId, (ushort)ResultCode.Success);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not open the booth of {clientTag}", owner.ClientTag);
            owner.SendResult(requestId, (ushort)ResultCode.DBError);
        }
        finally
        {
            Interlocked.Exchange(ref info.BoothTradeInProgress, 0);
        }
    }

    public void CheckStartable(GameClient client)
    {
        var info = client.ConnectionInfo;
        var level = info.CharacterLevel >= BoothRules.MinCharacterLevel;
        var code = level ? JudgePlace(info) : ResultCode.NotEnoughLevel;
        client.SendResult((ushort)GamePackets.TM_CS_CHECK_BOOTH_STARTABLE, (ushort)code, level ? 0 : BoothRules.MinCharacterLevel);
    }

    /// <summary>What the player is doing, then where: the order of <c>IsBoothOpenable</c>.</summary>
    private ResultCode JudgePlace(ConnectionInfo info) =>
        !CanStandAtBooth(info) ? ResultCode.NotActable
        : _places?.AllowsBooth(info) == false ? ResultCode.NotActableHere
        : ResultCode.Success;

    /// <summary><c>IsBoothOpenable</c> and <c>OpenBooth</c>: alive, on foot, not fighting nor casting, at no other booth.</summary>
    private static bool CanStandAtBooth(ConnectionInfo info) =>
        info.CharacterHandle != 0 && info.CharacterHp > 0 && !info.IsBoothOpen && info.WatchedBoothHandle is null
        && !info.IsTrading && !info.StorageSecurityCheck && info.RideHandle == 0 && !Riding.ItemRiding.IsRiding(info)
        && !info.IsUsingSkill;

    /// <summary>
    /// <c>OpenBooth</c>'s judgement of what the client declares: items of this bag, that may be traded, at a price, in a
    /// count the pile covers when they are sold. The official lets one item be declared twice; here it is refused, as two
    /// lines would each promise the same pile.
    /// </summary>
    private async Task<bool> AreDeclarableAsync(ConnectionInfo info, StartBoothRequest request)
    {
        var buying = request.Type == BoothTradeRules.BuyBooth;
        var declared = new HashSet<uint>();
        foreach (var line in request.Items)
        {
            if (line.Count <= 0 || line.Gold <= 0 || line.Gold > GoldRules.MaxCarried || !declared.Add(line.ItemHandle))
            {
                return false;
            }

            var item = await _characters.GetItemByHandleAsync(info.CharacterName, line.ItemHandle);
            if (item is null || !_rights.IsTradable(info, item) || (!buying && line.Count > item.Amount))
            {
                return false;
            }

            // A sample of a buying booth: one unit of what does not pile up, and never a creature already bound.
            if (buying && _useFlags is not null
                && !ItemObtainedNotice.IsJoinable(_useFlags.UseFlags((int)item.ItemResourceId), item.Flag)
                && (line.Count != 1 || GroundItemDropRules.HasSummonFlag(item.Flag)))
            {
                return false;
            }
        }

        return true;
    }

    public void PublishBoothStatus(GameClient owner)
    {
        var info = owner.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        _visibility.SendToObservers(owner,
            GameCharacterPackets.BuildStatusChange(info.CharacterHandle, ActorStatus.ForPlayer(info)),
            includeSelf: true);
    }

    public void CloseBooth(GameClient owner)
    {
        var info = owner.ConnectionInfo;
        if (!info.CloseBooth())
        {
            return;
        }

        info.IsSitting = false;
        PublishBoothStatus(owner);

        var closed = BoothPackets.BuildBoothClosed(info.CharacterHandle);
        foreach (var watcher in Watchers(owner))
        {
            watcher.ConnectionInfo.StopWatchingBooth();
            watcher.Connection.Send(closed);
        }
    }

    public async Task WithdrawAsync(GameClient owner, IReadOnlyCollection<uint> itemHandles)
    {
        if (!owner.ConnectionInfo.UpdateBooth(booth => BoothTradeRules.Withdraw(booth, itemHandles)))
        {
            return;
        }

        if (BoothTradeRules.IsExhausted(owner.ConnectionInfo.Booth))
        {
            CloseBooth(owner);
            return;
        }

        await RefreshWatchersAsync(owner);
    }

    public void HandleGetBoothsName(GameClient client, byte[] packet)
    {
        if (!BoothPackets.TryReadGetBoothsName(packet, out var handles))
        {
            _logger.Warning("Malformed TM_CS_GET_BOOTHS_NAME from {clientTag} (Length: {length}), dropped",
                client.ClientTag, packet.Length);
            return;
        }

        var names = new List<BoothName>(handles.Length);
        foreach (var handle in handles.Distinct())
        {
            if (_visibility.Registry.TryResolve(handle, out var owner)
                && owner.ConnectionInfo.Booth is { } booth)
            {
                names.Add(new BoothName(handle, booth.Name));
            }
        }

        client.Connection.Send(BoothPackets.BuildGetBoothsName(names));
    }

    public async Task HandleBuyAsync(GameClient buyer, byte[] packet)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_BUY_FROM_BOOTH;
        if (!BoothPackets.TryReadBuyFromBooth(packet, out var request))
        {
            _logger.Warning("Malformed TM_CS_BUY_FROM_BOOTH from {clientTag} (Length: {length})", buyer.ClientTag,
                packet.Length);
            buyer.SendResult(requestId, (ushort)ResultCode.InvalidArgument);
            return;
        }

        await RunExclusiveAsync(buyer, requestId, request.Target, async () =>
        {
            if (!TryResolveBooth(buyer, request.Target, out var ownerClient, out var refusal))
            {
                return refusal;
            }

            var owner = ownerClient.ConnectionInfo;

            // The motif the buyer sent must still describe the owner's item: a stale window (the stack
            // was split, sold or swapped since the 703) is refused rather than sold under another code.
            foreach (var line in request.Lines)
            {
                var item = await _characters.GetItemByHandleAsync(owner.CharacterName, line.ItemHandle);
                if (item is null || item.ItemResourceId != line.Code)
                {
                    return ResultCode.NotExist;
                }

                if (!_rights.IsTradable(owner, item))
                {
                    return ResultCode.NotActable;
                }
            }

            var (reserved, reservation) = owner.UpdateBooth(booth =>
            {
                var (next, result) = BoothTradeRules.ReservePurchase(booth, request.Lines);
                return (next, (next, result));
            });

            return await SettleAsync(reservation, reserved, ownerClient, customer: buyer, giver: ownerClient,
                receiver: buyer, isSell: true, requestId);
        });
    }

    public async Task HandleSellAsync(GameClient seller, byte[] packet)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_SELL_TO_BOOTH;
        if (!BoothPackets.TryReadSellToBooth(packet, out var request))
        {
            _logger.Warning("Malformed TM_CS_SELL_TO_BOOTH from {clientTag} (Length: {length})", seller.ClientTag,
                packet.Length);
            seller.SendResult(requestId, (ushort)ResultCode.InvalidArgument);
            return;
        }

        await RunExclusiveAsync(seller, requestId, request.Target, async () =>
        {
            if (!TryResolveBooth(seller, request.Target, out var ownerClient, out var refusal))
            {
                return refusal;
            }

            var owner = ownerClient.ConnectionInfo;
            var offered = await _characters.GetItemByHandleAsync(seller.ConnectionInfo.CharacterName,
                request.ItemHandle);
            if (offered is null)
            {
                return ResultCode.NotExist;
            }

            if (!_rights.IsTradable(seller.ConnectionInfo, offered))
            {
                return ResultCode.NotActable;
            }

            if (request.Count < 1 || request.Count > offered.Amount)
            {
                return ResultCode.NotEnoughItem;
            }

            // A buy booth names what it wants by sample items of its owner's bag. The offer must be the same make as
            // the sample, not only the same item: a booth that shows a +10 sword does not pay that price for a +0.
            var codeOf = new Dictionary<uint, int>();
            foreach (var declared in owner.Booth?.Items ?? Array.Empty<BoothOpenItem>())
            {
                var sample = await _characters.GetItemByHandleAsync(owner.CharacterName, declared.ItemHandle);
                if (sample is not null && ItemRights.IsSameMake(sample, offered))
                {
                    codeOf[declared.ItemHandle] = (int)sample.ItemResourceId;
                }
            }

            var (reserved, reservation) = owner.UpdateBooth(booth =>
            {
                var (next, result) = BoothTradeRules.ReserveSale(booth, request.ItemHandle,
                    (int)offered.ItemResourceId, request.Count, codeOf);
                return (next, (next, result));
            });

            return await SettleAsync(reservation, reserved, ownerClient, customer: seller, giver: seller,
                receiver: ownerClient, isSell: false, requestId);
        });
    }

    /// <summary>
    /// Carries a reservation out: gold first (judged and moved under each session's lock), then the items
    /// and both balances in one save. Every failure gives the gold and the reserved units back. The items
    /// go from <paramref name="giver"/> to <paramref name="receiver"/>, the gold the other way.
    /// </summary>
    private async Task<ResultCode> SettleAsync(BoothReservation reservation, StartBoothRequest reserved,
        GameClient ownerClient, GameClient customer, GameClient giver, GameClient receiver, bool isSell,
        ushort requestId)
    {
        var payer = receiver;
        var payee = giver;

        if (reservation.Result != ResultCode.Success)
        {
            return reservation.Result;
        }

        var owner = ownerClient.ConnectionInfo;
        var total = reservation.Total;
        try
        {
            if (_weights is not null && !_weights.CanCarry(receiver.ConnectionInfo, await WeightAsync(giver, reservation)))
            {
                Release(owner, reserved, reservation);
                return ResultCode.TooHeavy;
            }
        }
        catch
        {
            // The units go back on offer whatever keeps the trade from starting.
            Release(owner, reserved, reservation);
            throw;
        }

        using var paying = payer.ConnectionInfo.Settle();
        using var paid = payee.ConnectionInfo.Settle();
        if (paying is null || paid is null)
        {
            Release(owner, reserved, reservation);
            return ResultCode.NotExist;
        }

        if (!payer.ConnectionInfo.TryDebitGold(total))
        {
            Release(owner, reserved, reservation);
            return ResultCode.NotEnoughMoney;
        }

        if (!payee.ConnectionInfo.TryExpectGold(total, BoothTradeRules.MaxGold))
        {
            payer.ConnectionInfo.AddGold(total);
            Release(owner, reserved, reservation);
            return ResultCode.TooMuchMoney;
        }

        ItemTransferResult transfer;
        try
        {
            transfer = await _characters.TransferItemsAsync(new ItemTransfer(
                giver.ConnectionInfo.CharacterName,
                receiver.ConnectionInfo.CharacterName,
                reservation.Lines.Select(line => new ItemTransferLine(line.ItemHandle, line.Count)).ToArray(),
                giver.ConnectionInfo.CharacterGold + total,
                receiver.ConnectionInfo.CharacterGold)
            {
                MayLeave = item => _rights.IsTradable(giver.ConnectionInfo, item)
            });
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Booth trade between {giver} and {receiver} failed in the database",
                giver.ClientTag, receiver.ClientTag);
            transfer = null;
        }

        if (transfer?.Outcome != ItemTransferOutcome.Success)
        {
            payee.ConnectionInfo.ForgetExpectedGold(total);
            payer.ConnectionInfo.AddGold(total);
            Release(owner, reserved, reservation);
            return transfer is null ? ResultCode.DBError : RefusalOf(transfer.Outcome);
        }

        payee.ConnectionInfo.ReceiveExpectedGold(total);
        SendTradeFrames(giver, receiver, ownerClient, customer, isSell, reservation, transfer);
        customer.SendResult(requestId, (ushort)ResultCode.Success, unchecked((int)owner.CharacterHandle));

        _logger.Information("Booth trade {kind}: {giver} -> {receiver}, {lines} line(s), {total} gold",
            isSell ? "purchase" : "sale", giver.ClientTag, receiver.ClientTag, reservation.Lines.Count, total);

        await RefreshWatchersAsync(ownerClient);
        if (BoothTradeRules.IsExhausted(owner.Booth))
        {
            CloseBooth(ownerClient);
        }

        return ResultCode.Success;
    }

    private async Task<float> WeightAsync(GameClient giver, BoothReservation reservation)
    {
        var weight = 0f;
        foreach (var line in reservation.Lines)
        {
            var item = await _characters.GetItemByHandleAsync(giver.ConnectionInfo.CharacterName, line.ItemHandle);
            weight += item is null ? 0 : _weights.WeightOf((int)item.ItemResourceId, line.Count);
        }

        return weight;
    }

    /// <summary>
    /// What each side sees of a trade that went through: both gold balances, the giver's stacks shrinking
    /// or leaving (255 or 254), the receiver's new items (207), and the owner's <c>TM_SC_BOOTH_TRADE_INFO</c>
    /// (710) naming the customer and the traded items at their unit price.
    /// </summary>
    private static void SendTradeFrames(GameClient giver, GameClient receiver, GameClient ownerClient,
        GameClient customer, bool isSell, BoothReservation reservation, ItemTransferResult transfer)
    {
        foreach (var side in new[] { giver, receiver })
        {
            side.Connection.Send(GameCharacterPackets.BuildGoldUpdate(side.ConnectionInfo.CharacterGold,
                side.ConnectionInfo.CharacterChaos));
        }

        foreach (var moved in transfer.Moved)
        {
            giver.Connection.Send(moved.GiverRemaining == 0
                ? GameCharacterPackets.BuildDestroyItem(moved.GiverHandle)
                : GameCharacterPackets.BuildUpdateItemCount(moved.GiverHandle, moved.GiverRemaining));
        }

        foreach (var frame in GameCharacterPackets.BuildInventory(
                     transfer.Moved.Select(moved => moved.Received).Distinct().ToArray()))
        {
            receiver.Connection.Send(frame);
        }

        // The count is the units traded: the received row may be a larger pile they joined.
        var lines = reservation.Lines.ToDictionary(line => line.ItemHandle);
        var traded = transfer.Moved.Select(moved => new BoothWatchItem(
            ItemFixedInfo.FromItem(moved.Received) with { Count = lines[moved.GiverHandle].Count },
            lines[moved.GiverHandle].UnitPrice)).ToArray();
        ownerClient.Connection.Send(BoothPackets.BuildBoothTradeInfo(customer.ConnectionInfo.CharacterHandle,
            isSell, traded));
    }

    private async Task RefreshWatchersAsync(GameClient ownerClient)
    {
        var watchers = Watchers(ownerClient);
        if (watchers.Count == 0)
        {
            return;
        }

        var frame = await _watch.BuildWatchFrameAsync(ownerClient.ConnectionInfo);
        if (frame is null)
        {
            return;
        }

        foreach (var watcher in watchers)
        {
            watcher.Connection.Send(frame);
        }
    }

    /// <summary>The clients that see the owner and have its booth window open.</summary>
    private List<GameClient> Watchers(GameClient ownerClient)
    {
        var handle = ownerClient.ConnectionInfo.CharacterHandle;
        return _visibility.Observers(ownerClient)
            .Where(observer => observer.ConnectionInfo.WatchedBoothHandle == handle)
            .ToList();
    }

    /// <summary>
    /// The customer-side checks every trade shares: not one's own booth, the booth's window open, the
    /// owner connected and its booth open.
    /// </summary>
    private bool TryResolveBooth(GameClient customer, uint target, out GameClient ownerClient,
        out ResultCode refusal)
    {
        ownerClient = null;
        var info = customer.ConnectionInfo;

        if (target == info.CharacterHandle)
        {
            refusal = ResultCode.NotActable;
            return false;
        }

        if (info.WatchedBoothHandle != target)
        {
            refusal = ResultCode.NotActable;
            return false;
        }

        if (!_visibility.Registry.TryResolve(target, out ownerClient) || !ownerClient.ConnectionInfo.IsBoothOpen)
        {
            refusal = ResultCode.NotExist;
            return false;
        }

        refusal = ResultCode.Success;
        return true;
    }

    /// <summary>
    /// One trade per customer at a time, and every failure answered with the request id and the booth
    /// handle: a second request while the first awaits the database is dropped, as a double click would
    /// otherwise spend twice.
    /// </summary>
    private async Task RunExclusiveAsync(GameClient customer, ushort requestId, uint target,
        Func<Task<ResultCode>> trade)
    {
        var info = customer.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref info.BoothTradeInProgress, 1, 0) != 0)
        {
            _logger.Debug("Booth request {id} from {clientTag} dropped: a trade is already in progress", requestId,
                customer.ClientTag);
            return;
        }

        try
        {
            var result = await trade();
            if (result != ResultCode.Success)
            {
                _logger.Debug("Booth request {id} from {clientTag} on booth {target} refused: {result}", requestId,
                    customer.ClientTag, target, result);
                customer.SendResult(requestId, (ushort)result, unchecked((int)target));
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Booth request {id} from {clientTag} failed", requestId, customer.ClientTag);
            customer.SendResult(requestId, (ushort)ResultCode.DBError, unchecked((int)target));
        }
        finally
        {
            Interlocked.Exchange(ref info.BoothTradeInProgress, 0);
        }
    }

    private static void Release(ConnectionInfo owner, StartBoothRequest reserved, BoothReservation reservation)
    {
        owner.UpdateBooth(booth => (BoothTradeRules.Release(booth, reserved, reservation.Lines), 0));
    }

    private static ResultCode RefusalOf(ItemTransferOutcome outcome) => outcome switch
    {
        ItemTransferOutcome.ItemMissing => ResultCode.NotExist,
        ItemTransferOutcome.NotEnough => ResultCode.NotEnoughItem,
        ItemTransferOutcome.Worn => ResultCode.NotActable,
        _ => ResultCode.NotExist
    };
}
