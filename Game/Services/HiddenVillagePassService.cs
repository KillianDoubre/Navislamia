using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Serilog;

namespace Navislamia.Game.Services;

public interface IHiddenVillagePassService
{
    /// <summary>The seconds one pass item is worth, 0 when it is none.</summary>
    int SecondsOf(int itemCode);

    /// <summary>Adds the item's time to the account's pass and shows it.</summary>
    Task<bool> ExtendAsync(GameClient client, int itemCode, int count = 1);

    /// <summary>Shows the pass of a player who comes in, if the account has one.</summary>
    Task OnWorldEntryAsync(GameClient client);
}

/// <summary>
/// The "Travel Pass to Hidden Village" (<c>StructPlayer::SetSetSecrouteFreePass</c>): state 9004, which opens the teleporters
/// to the village and its free services, and one return ticket (910023), both for as long as the pass lasts. The official one
/// belongs to the account and is told by the billing service at each login; here the account's date is in the database
/// (<see cref="AccountPassEntity"/>) and the pass items (910000, 30 days; 910001, 90 days) move it forward as soon as they are
/// taken out of the item shop's storage: they are of a type the client does not use, and the official purchase opens the pass.
/// </summary>
public sealed class HiddenVillagePassService : IHiddenVillagePassService
{
    public const int ReturnTicket = 910023;

    /// <summary><c>GameRule::MAX_SECROUTE_REMAIN_TIME</c>, 200 days: the longest the client is shown. A login shows the rest.</summary>
    public static readonly TimeSpan LongestShown = TimeSpan.FromDays(200);

    private readonly ILogger _logger = Log.ForContext<HiddenVillagePassService>();
    private readonly DbContextOptions<TelecasterContext> _options;
    private readonly ICharacterService _characters;
    private readonly ISkillCastService _states;
    private readonly IItemMatchCatalog _items;
    private readonly TimeProvider _time;

    /// <summary>Two passes used at once add up.</summary>
    private readonly SemaphoreSlim _writing = new(1, 1);

    public HiddenVillagePassService(DbContextOptions<TelecasterContext> options, ICharacterService characters,
        ISkillCastService states, IItemMatchCatalog items, TimeProvider time = null)
    {
        _options = options;
        _characters = characters;
        _states = states;
        _items = items;
        _time = time ?? TimeProvider.System;
    }

    public int SecondsOf(int itemCode) => _items.TryGetFields(itemCode, out var row) ? row.Birth.Period : 0;

    public async Task<bool> ExtendAsync(GameClient client, int itemCode, int count = 1)
    {
        var seconds = (double)SecondsOf(itemCode) * count;
        if (seconds <= 0) return false;
        DateTime end;
        await _writing.WaitAsync();
        try
        {
            await using var db = new TelecasterContext(_options);
            var account = client.ConnectionInfo.AccountId;
            var row = await db.AccountPasses.FirstOrDefaultAsync(pass => pass.AccountId == account);
            if (row is null) db.AccountPasses.Add(row = new AccountPassEntity { AccountId = account });
            var now = _time.GetUtcNow().UtcDateTime;
            end = row.ExpiresAt = (row.ExpiresAt > now ? row.ExpiresAt : now).AddSeconds(seconds);
            await db.SaveChangesAsync();
        }
        finally
        {
            _writing.Release();
        }

        _logger.Information("The Hidden Village pass of account {account} lasts until {end:u}", client.ConnectionInfo.AccountName, end);
        await ShowAsync(client, end);
        return true;
    }

    public async Task OnWorldEntryAsync(GameClient client)
    {
        try
        {
            await using var db = new TelecasterContext(_options);
            var account = client.ConnectionInfo.AccountId;
            var end = await db.AccountPasses.AsNoTracking().Where(pass => pass.AccountId == account)
                .Select(pass => (DateTime?)pass.ExpiresAt).FirstOrDefaultAsync();
            if (end > _time.GetUtcNow().UtcDateTime) await ShowAsync(client, end.Value);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read the Hidden Village pass of {clientTag}", client.ClientTag);
        }
    }

    /// <summary>
    /// The state and the ticket run out by themselves with the pass. The pass is already saved: a ticket that could not be
    /// written comes back at the next login.
    /// </summary>
    private async Task ShowAsync(GameClient client, DateTime end)
    {
        var info = client.ConnectionInfo;
        var left = end - _time.GetUtcNow().UtcDateTime;
        if (left > LongestShown) left = LongestShown;
        if (info.CharacterHandle == 0 || left <= TimeSpan.Zero) return;
        _states.RemoveState(client, NpcScriptService.HiddenVillagePassState);
        _states.ApplyState(client, NpcScriptService.HiddenVillagePassState, 1, ServerClock.FromSeconds((int)left.TotalSeconds));
        try
        {
            var (ticket, removed) = await _characters.KeepOneUntilAsync(info.CharacterName, ReturnTicket, end);
            foreach (var handle in removed) client.Connection.Send(GameCharacterPackets.BuildDestroyItem(handle));
            if (ticket is null) return;
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { ticket })) client.Connection.Send(frame);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not give the Hidden Village return pass of {clientTag}", client.ClientTag);
        }
    }
}
