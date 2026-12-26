using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Auction;
using Serilog;

namespace Navislamia.Game.Services;

public interface IDonationRewardService
{
    /// <summary>World entry: last month's ten best donors hear that their wings wait at the altar.</summary>
    Task AnnounceAsync(GameClient client);

    /// <summary>The altar opens: the wings of last month's rank are given, once, and the client told.</summary>
    Task GiveAsync(GameClient client, uint altarHandle);
}

/// <summary>
/// <c>SCRIPT_ShowDonationMenu</c> and <c>RankingManager</c>: the ten best donors of a month wear its wings during the next
/// one, and the wings end when that month is settled.
/// </summary>
public sealed class DonationRewardService : IDonationRewardService
{
    /// <summary><c>TS_SC_DIALOG::TYPE_DONATION_REWARD_NOTIFY</c>.</summary>
    private const int NotifyDialogType = 6;
    private const int Ranks = 10;
    private const decimal LeastScore = 100m;
    private static readonly TimeSpan LeastLife = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger = Log.ForContext<DonationRewardService>();
    private readonly DbContextOptions<TelecasterContext> _options;
    private readonly ICharacterService _characters;
    private readonly CharacterGate _gate;
    private readonly IAuctionCatalog _names;
    private readonly IItemUseCatalog _flags;
    private readonly TimeProvider _time;

    public DonationRewardService(DbContextOptions<TelecasterContext> options, ICharacterService characters, CharacterGate gate,
        IAuctionCatalog names = null, IItemUseCatalog flags = null, TimeProvider time = null)
    {
        _options = options;
        _characters = characters;
        _gate = gate;
        _names = names;
        _flags = flags;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The wings of a rank: the first three have their own.</summary>
    public static int ItemOf(int rank) => rank switch { 1 => 3630024, 2 => 3630023, 3 => 3630022, _ => 3630021 };

    /// <summary>The month whose ranking is rewarded at <paramref name="now"/>, and when its wings end, on the server's clock.</summary>
    public static (int Period, DateTime End) SettlementOf(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        var month = new DateTime(local.Year, local.Month, 1);
        var before = month.AddMonths(-1);
        return (before.Year * 100 + before.Month, TimeZoneInfo.ConvertTimeToUtc(month.AddMonths(1), TimeZoneInfo.Local));
    }

    public async Task AnnounceAsync(GameClient client)
    {
        try
        {
            await using var db = new TelecasterContext(_options);
            if (await RankAsync(db, client.ConnectionInfo.CharacterHandle, SettlementOf(_time.GetUtcNow()).Period) == 0) return;
            client.Connection.Send(GameChatPackets.BuildChat("@NOTICE", (byte)ChatType.Notice, "@6748"));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read the donation reward of {clientTag}", client.ClientTag);
        }
    }

    public async Task GiveAsync(GameClient client, uint altarHandle)
    {
        var info = client.ConnectionInfo;
        try
        {
            using var settlement = info.Settle();
            if (settlement is null) return;
            var (name, id) = (info.CharacterName, info.CharacterHandle);
            var now = _time.GetUtcNow();
            var (period, end) = SettlementOf(now);
            var rank = await _gate.RunAsync(name, () => TakeAsync(id, period, taken: true));
            // The official spends the reward of the very last minute too: the wings would be gone at once.
            if (rank == 0 || end - now.UtcDateTime < LeastLife) return;

            DataAccess.Entities.Telecaster.ItemEntity wings = null;
            try
            {
                wings = await _characters.AddItemUntilAsync(name, ItemOf(rank), end);
            }
            finally
            {
                if (wings is null) await _gate.RunAsync(name, () => TakeAsync(id, period, taken: false));
            }

            if (wings is null) return;
            _logger.Information("{character} takes the wings of rank {rank} of the donations of {period}", name, rank, period);
            ItemObtainedNotice.Send(client, _names, _flags, wings, 1);
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { wings })) client.Connection.Send(frame);
            client.Connection.Send(GameNpcDialogPackets.BuildDialog(altarHandle, "DONATION_REWARD", string.Empty,
                Array.Empty<NpcDialogMenuEntry>(), NotifyDialogType));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not give the donation reward of {clientTag}", client.ClientTag);
        }
    }

    /// <summary>The rank whose reward is taken (or given back), 0 for none.</summary>
    private async Task<int> TakeAsync(long characterId, int period, bool taken)
    {
        await using var db = new TelecasterContext(_options);
        var rank = taken ? await RankAsync(db, characterId, period) : 0;
        if (taken && rank == 0) return 0;
        var score = await db.DonationScores.SingleAsync(row => row.CharacterId == characterId && row.Period == period);
        score.RewardTaken = taken;
        await db.SaveChangesAsync();
        return rank;
    }

    /// <summary>The rank among the ten best, 0 below them, under the least score, or once the reward is taken.</summary>
    private static async Task<int> RankAsync(TelecasterContext db, long characterId, int period)
    {
        var best = await db.DonationScores.AsNoTracking().Where(row => row.Period == period && row.Score >= LeastScore
                && db.Characters.Any(owner => owner.Id == row.CharacterId))
            .OrderByDescending(row => row.Score).ThenBy(row => row.CharacterId).Take(Ranks)
            .Select(row => new { row.CharacterId, row.RewardTaken }).ToListAsync();
        return best.FindIndex(row => row.CharacterId == characterId && !row.RewardTaken) + 1;
    }
}
