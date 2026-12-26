using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Weight;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Handles <c>TM_CS_DONATE_ITEM</c> (258). The scope: read the frame, judge the
/// offer, take the gold / jp / item units out of the character, acknowledge. The gifts become moral points
/// like the official <c>onDonateItem</c> (gold / 10 000, an item's base price / 10 000 per unit), and
/// <c>TM_CS_DONATE_REWARD</c> (259) spends them on the official reward items (<see cref="RewardAsync"/>).
/// </summary>
public class ItemDonateService : IItemDonateService
{
    private const ushort DonateRequestId = (ushort)GamePackets.TM_CS_DONATE_ITEM;

    private readonly ILogger _logger = Log.ForContext<ItemDonateService>();
    private readonly ICharacterService _characterService;
    private readonly DonationStore _store;
    private readonly IInventoryChangeFeed _feed;

    public ItemDonateService(ICharacterService characterService, DonationStore store, IInventoryChangeFeed feed)
    {
        _characterService = characterService;
        _store = store;
        _feed = feed;
    }

    /// <summary><c>GameRule::DONATE_GOLD_UNIT_COUNT</c>: 10 000 gold (or 10 000 of an item's price) for one moral point.</summary>
    public const decimal DonateGoldUnitCount = 10000m;

    /// <summary><c>GameRule::DONATION_POINT_FOR_REWARD_ITEM</c>, the moral points each reward grade costs.</summary>
    public static readonly decimal[] RewardCost = { 1000m, 5000m, 10000m, 30000m };

    /// <summary><c>GameRule::DONATION_REWARD_ITEM_CODE</c>, the item each reward grade gives.</summary>
    public static readonly int[] RewardItem = { 3620026, 3620025, 3620024, 3620023 };

    /// <summary>
    /// <c>GameRule::GetDonationRewardMoralPoint</c>: the moral points an amount of gold (or an item's base price times
    /// its count) is worth, kept to the four decimals of <c>c_fixed10</c>.
    /// </summary>
    public static decimal MoralPoints(long goldValue) =>
        decimal.Truncate(Math.Max(0, goldValue) / DonateGoldUnitCount * 10000m) / 10000m;

    /// <summary>
    /// <c>onDonateReward</c>: the moral points (the negative of the immorality) buy reward items, the grades' costs
    /// summed first and refused as a whole (<c>NotOwn</c>) when they are not covered. The caller sends the result.
    /// </summary>
    public async Task<ResultCode> RewardAsync(GameClient client,
        IReadOnlyList<GameActionPackets.DonateRewardEntry> rewards)
    {
        var info = client.ConnectionInfo;
        if (rewards is null || rewards.Count == 0)
        {
            return ResultCode.Success;
        }

        if (rewards.Any(r => r.RewardType < 0 || r.RewardType >= RewardCost.Length))
        {
            return ResultCode.InvalidArgument;
        }

        var cost = rewards.Sum(r => RewardCost[r.RewardType] * r.Count);
        using var settlement = info.Settle();
        if (settlement is null) return ResultCode.NotActable;

        // The points leave before the first item is added: two requests sent together would both find them there.
        lock (info.ProgressLock)
        {
            if (cost > -info.ImmoralPoint)
            {
                // The official answer when the moral points do not cover the selection (string 223).
                return ResultCode.NotOwn;
            }

            info.ImmoralPoint += cost;
        }

        var given = ItemDealResult.Refused;
        try
        {
            // One save for the whole selection: all of it is given, or none and the points come back.
            given = await _characterService.DealAsync(info.CharacterName, new ItemDeal
            {
                Given = rewards.Where(r => r.Count > 0).Select(r => new ItemGrant(RewardItem[r.RewardType], r.Count)).ToArray(),
                Purse = () => new Purse(info.CharacterGold, ImmoralPoint: info.GetPvpProgress().ImmoralPoint)
            });
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not give the donation rewards of {clientTag}", client.ClientTag);
        }

        if (!given.Done)
        {
            lock (info.ProgressLock) info.ImmoralPoint -= cost;
            return ResultCode.DBError;
        }

        foreach (var frame in GameCharacterPackets.BuildInventory(given.Given.ToArray())) client.Connection.Send(frame);
        MoralityRules.Set(client, info.ImmoralPoint);
        return ResultCode.Success;
    }

    public async Task DonateAsync(GameClient client, GameActionPackets.DonateItemRequest request)
    {
        var info = client.ConnectionInfo;
        using var settlement = info.Settle();
        if (settlement is null) return;

        // No reference fills TM_SC_RESULT.value for this packet, so it stays at the default of
        // SendResult rather than carrying a guessed handle.
        const int value = 0;

        var shape = DonateRules.CheckShape(request);
        if (shape != ResultCode.Success)
        {
            client.SendResult(DonateRequestId, (ushort)shape, value);
            return;
        }

        var result = ResultCode.DBError;
        try { result = await _store.DonateAsync(client, request); }
        catch (Exception exception) { _logger.Error(exception, "Could not commit donation of {Client}", client.ClientTag); }
        if (result == ResultCode.Success) _feed?.Publish(info.CharacterName);
        client.SendResult(DonateRequestId, (ushort)result, value);
    }
}
