using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Serilog;

namespace Navislamia.Game.Services;

public class InventoryService : IInventoryService
{
    private const ushort ArrangeRequestId = (ushort)GamePackets.TM_CS_ARRANGE_ITEM;

    // ITEM_ARRANGE_COOL_TIME is 3000 in the shipped PDB, and an ar_time tick is 10 ms: 30 seconds,
    // which is exactly what the client greys its sort button for. The two were never in conflict.
    private static readonly TimeSpan ArrangeCooldown =
        TimeSpan.FromSeconds(3000d / ServerClock.TicksPerSecond);

    private readonly ILogger _logger = Log.ForContext<InventoryService>();
    private readonly ICharacterService _characterService;
    private readonly IItemSortCatalog _catalog;
    private readonly IStorageRepository _storageRepository;
    private readonly CharacterGate _gate;

    public InventoryService(ICharacterService characterService, IItemSortCatalog catalog,
        IStorageRepository storageRepository = null, CharacterGate gate = null)
    {
        _characterService = characterService;
        _catalog = catalog;
        _storageRepository = storageRepository;
        _gate = gate;
    }

    public async Task SwapPositionsAsync(GameClient client, GameActionPackets.ChangeItemPositionRequest request)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_CHANGE_ITEM_POSITION;
        var info = client.ConnectionInfo;
        var target = unchecked((int)info.CharacterHandle);
        if (request.IsStorage)
        {
            if (!info.StorageSecurityCheck || _storageRepository is null)
            {
                client.SendResult(requestId, (ushort)ResultCode.NotActable, target);
                return;
            }

            await info.StorageLock.WaitAsync();
            try
            {
                var swapped = await RunGatedAsync(info.CharacterName, () =>
                    _storageRepository.SwapStoragePositionsAsync(info.CharacterName, request.ItemHandle1,
                        request.ItemHandle2));
                if (swapped is null)
                {
                    client.SendResult(requestId, (ushort)ResultCode.NotExist, target);
                    return;
                }

                SendInventory(client, swapped, inStorage: true);
                client.SendResult(requestId, (ushort)ResultCode.Success, target);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not swap storage items {first} and {second} for {clientTag}",
                    request.ItemHandle1, request.ItemHandle2, client.ClientTag);
                client.SendResult(requestId, (ushort)ResultCode.DBError, target);
            }
            finally
            {
                info.StorageLock.Release();
            }

            return;
        }

        try
        {
            var swapped = await _characterService.SwapItemPositionsAsync(info.CharacterName,
                request.ItemHandle1, request.ItemHandle2);
            if (swapped is null)
            {
                client.SendResult(requestId, (ushort)ResultCode.NotExist, target);
                return;
            }

            SendInventory(client, swapped, inStorage: false);
            client.SendResult(requestId, (ushort)ResultCode.Success, target);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not swap items {first} and {second} for {clientTag}",
                request.ItemHandle1, request.ItemHandle2, client.ClientTag);
            client.SendResult(requestId, (ushort)ResultCode.DBError, target);
        }
    }

    public async Task EraseAsync(GameClient client, GameActionPackets.EraseItemRequest[] requests)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_ERASE_ITEM;
        var info = client.ConnectionInfo;
        var target = unchecked((int)info.CharacterHandle);

        try
        {
            // EraseItem_ starts with IsErasable (StructPlayer.cpp:2792): what a creature or the pet out holds is not
            // destroyed, and onEraseItem writes no record for it.
            requests = requests.Where(request => Creatures.HeldItemRules.IsErasable(info, request.ItemHandle)).ToArray();
            var erasedFromInventory = requests.Length == 0
                ? Array.Empty<(uint Handle, long Count)>()
                : await _characterService.EraseItemsAsync(info.CharacterName, requests);

            IReadOnlyList<(uint Handle, long Removed, long Remaining)> erasedFromStorage =
                Array.Empty<(uint Handle, long Removed, long Remaining)>();
            if (info.StorageSecurityCheck && _storageRepository is not null && requests.Length > erasedFromInventory.Count)
            {
                var erasedHandles = erasedFromInventory.Select(entry => entry.Handle).ToHashSet();
                var remaining = requests.Where(request => !erasedHandles.Contains(request.ItemHandle)).ToArray();
                if (remaining.Length > 0)
                {
                    await info.StorageLock.WaitAsync();
                    try
                    {
                        erasedFromStorage = await RunGatedAsync(info.CharacterName, () =>
                            _storageRepository.EraseStorageItemsAsync(info.CharacterName, remaining))
                            ?? Array.Empty<(uint Handle, long Removed, long Remaining)>();
                    }
                    finally
                    {
                        info.StorageLock.Release();
                    }
                }
            }

            if (erasedFromInventory.Count == 0 && erasedFromStorage.Count == 0)
            {
                client.SendResult(requestId, (ushort)ResultCode.NotExist, target);
                return;
            }

            if (erasedFromInventory.Count > 0)
            {
                client.Connection.Send(GameCharacterPackets.BuildEraseItem(erasedFromInventory));
            }

            // The Epic 7.3 storage window updates its list from TS_SC_DESTROY_ITEM (254) / TS_SC_UPDATE_ITEM_COUNT (255),
            // whereas TM_SC_ERASE_ITEM (209) only updates the character's bag.
            foreach (var entry in erasedFromStorage)
            {
                client.Connection.Send(entry.Remaining <= 0
                    ? GameCharacterPackets.BuildDestroyItem(entry.Handle)
                    : GameCharacterPackets.BuildUpdateItemCount(entry.Handle, entry.Remaining));
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not erase {count} items for {clientTag}", requests.Length,
                client.ClientTag);
            client.SendResult(requestId, (ushort)ResultCode.DBError, target);
        }
    }

    public async Task ArrangeAsync(GameClient client, bool isStorage)
    {
        var info = client.ConnectionInfo;
        // The value names the window whose sort button answers (SGameInterface.cpp:7184): the storage unless it is zero.
        var target = isStorage ? 1 : 0;
        var now = DateTime.UtcNow;

        if (isStorage)
        {
            if (!info.StorageSecurityCheck || _storageRepository is null)
            {
                client.SendResult(ArrangeRequestId, (ushort)ResultCode.NotActable, target);
                return;
            }

            if (now < info.NextStorageArrangeAt)
            {
                client.SendResult(ArrangeRequestId, (ushort)ResultCode.CoolTime, target);
                return;
            }

            await info.StorageLock.WaitAsync();
            try
            {
                var items = await RunGatedAsync(info.CharacterName, () =>
                    _storageRepository.ArrangeStorageAsync(info.CharacterName, _catalog));
                if (items is null)
                {
                    client.SendResult(ArrangeRequestId, (ushort)ResultCode.NotExist, target);
                    return;
                }

                info.NextStorageArrangeAt = now + ArrangeCooldown;
                SendInventory(client, items, inStorage: true);
                client.SendResult(ArrangeRequestId, (ushort)ResultCode.Success, target);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not arrange the storage for {clientTag}", client.ClientTag);
                client.SendResult(ArrangeRequestId, (ushort)ResultCode.DBError, target);
            }
            finally
            {
                info.StorageLock.Release();
            }

            return;
        }

        if (now < info.NextInventoryArrangeAt)
        {
            client.SendResult(ArrangeRequestId, (ushort)ResultCode.CoolTime, target);
            return;
        }

        try
        {
            var items = await _characterService.ArrangeInventoryAsync(info.CharacterName, _catalog);
            if (items is null)
            {
                client.SendResult(ArrangeRequestId, (ushort)ResultCode.NotExist, target);
                return;
            }

            info.NextInventoryArrangeAt = now + ArrangeCooldown;
            SendInventory(client, items, inStorage: false);
            client.SendResult(ArrangeRequestId, (ushort)ResultCode.Success, target);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not arrange the inventory for {clientTag}", client.ClientTag);
            client.SendResult(ArrangeRequestId, (ushort)ResultCode.DBError, target);
        }
    }

    private Task<T> RunGatedAsync<T>(string characterName, Func<Task<T>> operation) =>
        _gate is not null ? _gate.RunAsync(characterName, operation) : operation();

    private static void SendInventory(GameClient client, ItemEntity[] items, bool inStorage)
    {
        foreach (var packet in GameCharacterPackets.BuildInventory(items, inStorage: inStorage))
        {
            client.Connection.Send(packet);
        }
    }
}
