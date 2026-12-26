using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>What a bag lost to time: the items gone, and those that only lost their element.</summary>
public sealed record ExpiredItems(CharacterEntity Character, IReadOnlyList<ItemEntity> Removed, IReadOnlyList<ItemEntity> Faded);

/// <summary>
/// The items of limited duration (<c>StructPlayer::ClearExpiredItem</c>, asked every second): the session knows when the
/// next one runs out, so the database is only read then. Whatever holds the item lets go of it first: the body, a creature,
/// the belt, the pet it calls, the booth it is sold at.
/// </summary>
public sealed class ItemExpiryService
{
    private readonly ILogger _logger = Log.ForContext<ItemExpiryService>();
    private readonly IPlayerVisibilityService _players;
    private readonly ICharacterService _characters;
    private readonly IEquipmentService _equipment;
    private readonly Creatures.ICreatureService _creatures;
    private readonly Belt.IBeltService _belt;
    private readonly Pets.IPetSummonService _pets;
    private readonly IBoothTradeService _booths;

    public ItemExpiryService(IPlayerVisibilityService players, ICharacterService characters, IEquipmentService equipment,
        Creatures.ICreatureService creatures, Belt.IBeltService belt, Pets.IPetSummonService pets, IBoothTradeService booths)
    {
        _players = players;
        _characters = characters;
        _equipment = equipment;
        _creatures = creatures;
        _belt = belt;
        _pets = pets;
        _booths = booths;
    }

    public void Start() => PeriodicLoop.Start("item-expiry", TimeSpan.FromSeconds(1), () => Tick(DateTime.UtcNow));

    public void Tick(DateTime now)
    {
        foreach (var client in _players.Registry.Clients)
        {
            var next = Interlocked.Read(ref client.ConnectionInfo.NextItemExpiry);
            if (next != 0 && next <= now.Ticks)
            {
                _ = RemoveExpiredAsync(client);
            }
        }
    }

    public async Task RemoveExpiredAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        // The creatures are read a little after the entry; until then nobody could take a card or its gear back.
        if (!info.CreatureCardsLoaded || Interlocked.CompareExchange(ref info.ItemExpiryInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            using var settlement = info.Settle();
            if (settlement is null) return;
            var name = info.CharacterName;
            var now = DateTime.UtcNow;
            var expired = (await _characters.GetCarriedItemsAsync(name)).Where(item => ItemPeriod.IsExpired(item, now)).ToArray();
            await _booths.WithdrawAsync(client, expired.Select(item => (uint)item.Id).ToArray());
            await _equipment.TakeOffAsync(client, expired.Where(ItemWearRules.IsWornByPlayer).Select(item => item.WearInfo).ToArray());
            foreach (var item in expired)
            {
                var slot = Array.IndexOf(info.BeltItemIds, item.Id);
                if (slot >= 0)
                {
                    await _belt.PutOffAsync(client, slot);
                    // The belt does not change while its owner is dead or frightened: everything waits for the next second.
                    if (Array.IndexOf(info.BeltItemIds, item.Id) >= 0) return;
                }

                _pets.Dismiss(client, (uint)item.Id);
                await _creatures.ReleaseItemAsync(client, item);
            }

            // Its publication sends a creature back with its card and reads the next expiry.
            var gone = await _characters.RemoveExpiredItemsAsync(name);
            foreach (var item in gone.Removed)
            {
                client.Connection.Send(GameCharacterPackets.BuildDestroyItem((uint)item.Id));
                client.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Notice, $"ITEM_EXPIRE|{item.ItemResourceId}"));
                _logger.Information("{character} lost {count} x {resource} ({item}): its period is over", name, item.Amount,
                    item.ItemResourceId, item.Id);
            }

            if (gone.Faded.Count > 0)
            {
                foreach (var frame in GameCharacterPackets.BuildInventory(gone.Faded.ToArray())) client.Connection.Send(frame);
                if (gone.Faded.Any(ItemWearRules.IsWornByPlayer)) _equipment.PublishWear(client, gone.Character);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not remove the items that ran out for {clientTag}", client.ClientTag);
        }
        finally
        {
            Interlocked.Exchange(ref info.ItemExpiryInProgress, 0);
        }
    }
}
