using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;

namespace Navislamia.Game.DataAccess.Repositories;

/// <summary>
/// Reads and moves the storage rows of an account. Both the storage list and the inventory list are the
/// item table, so one context owns the whole move: the destination slot has to be counted on the very
/// rows the moved stack is about to leave or join.
/// <para>
/// That context lives for one call only. It used to live as long as the server, next to the character
/// service's own long-lived context: each kept whatever it had loaded, so an item the other one had moved
/// or deleted could be read stale here, and its change tracker grew with every storage ever opened.
/// </para>
/// </summary>
public class StorageRepository : IStorageRepository
{
    private readonly DbContextOptions<TelecasterContext> _options;

    private readonly IItemUseCatalog _itemUse;
    private readonly ItemRights _rights;

    public StorageRepository(DbContextOptions<TelecasterContext> options, IItemUseCatalog itemUse = null,
        ItemRights rights = null)
    {
        _rights = rights ?? ItemRights.SessionOnly;
        _itemUse = itemUse;
        _options = options;
    }

    public async Task<ItemEntity[]> GetStorageItemsAsync(string characterName)
    {
        await using var context = new TelecasterContext(_options);
        var character = await context.Characters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CharacterName == characterName);
        if (character is null)
        {
            return Array.Empty<ItemEntity>();
        }

        // What ran out while it was stored is gone (StructPlayer::clearExpiredItem goes over the storage too).
        var now = DateTime.UtcNow;
        var expired = await StorageRows(context, AccountIdOf(character)).Where(item => item.ExpiresAt <= now).ToArrayAsync();
        if (expired.Length > 0)
        {
            context.Items.RemoveRange(expired);
            await context.SaveChangesAsync();
        }

        return await StorageRows(context, AccountIdOf(character)).AsNoTracking().OrderBy(item => item.Idx)
            .ToArrayAsync();
    }

    public async Task<StorageMoveResult> MoveAsync(string characterName, uint itemHandle, bool toStorage, long count)
    {
        await using var context = new TelecasterContext(_options);
        var character = await context.Characters.FirstOrDefaultAsync(c => c.CharacterName == characterName);
        if (character is null)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.UnknownCharacter);
        }

        var item = await context.Items.FirstOrDefaultAsync(row => row.Id == itemHandle);
        if (item is null)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.UnknownHandle);
        }

        var accountId = AccountIdOf(character);
        var inInventory = StorageRules.IsInventoryRow(item, character.Id);
        var inStorage = StorageRules.IsStorageRow(item, accountId);
        if (!inInventory && !inStorage)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.AccessDenied);
        }

        // NGemity resolves the handle globally and only acts when the item sits on the side the mode
        // names (WorldSession.cpp:1628-1637) — an item already in its destination list is left alone.
        if (toStorage ? !inInventory : !inStorage)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.Ignored);
        }

        // A worn item, a bound card or a resource flagged against the storage stays in the inventory, silently:
        // MoveInventoryToStorage returns false into the call site's "do nothing" branch.
        if (toStorage && (!StorageRules.IsStorable(item) || !_rights.IsStorable(item)))
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.Ignored);
        }

        var moved = StorageRules.MoveCount(count, item.Amount);
        if (moved <= 0)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.Ignored);
        }

        // A stack joins the pile of the same item its destination holds (StructInventory::Push), even in a full storage.
        var candidates = await DestinationRows(context, character, accountId, toStorage)
            .Where(row => row.ItemResourceId == item.ItemResourceId).ToArrayAsync();
        if (ItemPiles.FindJoinable(candidates, item, _itemUse) is { } pile)
        {
            pile.Amount = checked(pile.Amount + moved);
            if (moved == item.Amount)
            {
                context.Items.Remove(item);
                await context.SaveChangesAsync();
                return new StorageMoveResult(StorageMoveOutcome.Moved, pile, null, 0);
            }

            item.Amount -= moved;
            await context.SaveChangesAsync();
            return new StorageMoveResult(StorageMoveOutcome.Split, pile, item, item.Amount);
        }

        var held = await DestinationRows(context, character, accountId, toStorage).GroupBy(_ => 1)
            .Select(rows => new { Count = rows.Count(), Last = rows.Max(row => row.Idx) }).FirstOrDefaultAsync();

        // The official onStorage refuses a deposit once the storage holds its maximum count of stacks
        // (game.max_storage_item_count, 1000).
        if (toStorage && held?.Count >= StorageRules.Capacity)
        {
            return StorageMoveResult.Refused(StorageMoveOutcome.StorageFull);
        }

        // The last place, like the official push: the gap this item leaves behind is closed by the save.
        var slot = Math.Max(InventoryArrange.FirstIndex, (held?.Last ?? 0) + 1);

        if (moved == item.Amount)
        {
            StorageRules.Own(item, toStorage, character.Id, accountId);
            item.Idx = slot;
            await context.SaveChangesAsync();
            return new StorageMoveResult(StorageMoveOutcome.Moved, item, null, 0);
        }

        var destination = StorageRules.Divide(item, moved, slot);
        StorageRules.Own(destination, toStorage, character.Id, accountId);
        item.Amount -= moved;
        context.Items.Add(destination);
        await context.SaveChangesAsync();
        return new StorageMoveResult(StorageMoveOutcome.Split, destination, item, item.Amount);
    }

    public async Task<long> GetStorageGoldAsync(string characterName)
    {
        await using var context = new TelecasterContext(_options);
        var accountId = await context.Characters.AsNoTracking().Where(c => c.CharacterName == characterName)
            .Select(c => (long?)c.AccountId).FirstOrDefaultAsync();
        if (accountId is null)
        {
            return 0;
        }

        return await context.AccountStorageGolds.AsNoTracking().Where(row => row.AccountId == accountId)
            .Select(row => row.Gold).FirstOrDefaultAsync();
    }

    public async Task SaveGoldAsync(string characterName, long carried, long stored)
    {
        await using var context = new TelecasterContext(_options);
        var character = await context.Characters.FirstOrDefaultAsync(c => c.CharacterName == characterName)
                        ?? throw new InvalidOperationException($"No character named {characterName}");

        var row = await context.AccountStorageGolds.FirstOrDefaultAsync(r => r.AccountId == character.AccountId);
        if (row is null)
        {
            context.AccountStorageGolds.Add(new AccountStorageGoldEntity { AccountId = character.AccountId, Gold = stored });
        }
        else
        {
            row.Gold = stored;
        }

        character.Gold = carried;
        await context.SaveChangesAsync();
    }

    public Task<ItemEntity[]> ArrangeStorageAsync(string characterName, IItemSortCatalog catalog)
    {
        return PlaceItemsAsync(characterName, items =>
        {
            var keys = Array.ConvertAll(items, item => ItemOrderKey.Of(item, catalog));
            InventoryArrange.Apply(items, keys);
            return true;
        });
    }

    public Task<ItemEntity[]> SwapStoragePositionsAsync(string characterName, uint itemHandle1, uint itemHandle2)
    {
        return PlaceItemsAsync(characterName, items =>
        {
            var first = Array.Find(items, item => (uint)item.Id == itemHandle1);
            var second = Array.Find(items, item => (uint)item.Id == itemHandle2);
            if (first is null || second is null || ReferenceEquals(first, second))
            {
                return false;
            }

            InventoryArrange.EnsureContiguousIndices(items);
            (first.Idx, second.Idx) = (second.Idx, first.Idx);
            return true;
        });
    }

    /// <summary>
    /// Changes the places of the storage only, as <c>CharacterService.PlaceItemsAsync</c> does for the bag: one untracked
    /// read of the rows and one statement for all the items that moved. Null, and nothing written, for an unknown character
    /// or when <paramref name="change"/> refuses.
    /// </summary>
    private async Task<ItemEntity[]> PlaceItemsAsync(string characterName, Func<ItemEntity[], bool> change)
    {
        await using var context = new TelecasterContext(_options);
        var character = await context.Characters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CharacterName == characterName);
        if (character is null)
        {
            return null;
        }

        var items = await StorageRows(context, AccountIdOf(character)).AsNoTracking().OrderBy(item => item.Idx)
            .ToArrayAsync();
        var places = items.ToDictionary(item => item.Id, item => item.Idx);
        if (!change(items))
        {
            return null;
        }

        await ItemPlaces.SaveAsync(context, items.Where(item => places[item.Id] != item.Idx).ToArray());
        return items;
    }

    public async Task<IReadOnlyList<(uint Handle, long Removed, long Remaining)>> EraseStorageItemsAsync(string characterName,
        IReadOnlyList<GameActionPackets.EraseItemRequest> requests)
    {
        var erased = new List<(uint Handle, long Removed, long Remaining)>(requests.Count);
        await using var context = new TelecasterContext(_options);
        var character = await context.Characters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CharacterName == characterName);
        if (character is null)
        {
            return erased;
        }

        var handles = requests.Select(request => (long)request.ItemHandle).ToArray();
        var items = await StorageRows(context, AccountIdOf(character)).Where(item => handles.Contains(item.Id)).ToListAsync();
        foreach (var request in requests)
        {
            if (request.Count <= 0)
            {
                continue;
            }

            var item = items.FirstOrDefault(row => (uint)row.Id == request.ItemHandle);
            if (item is null)
            {
                continue;
            }

            var removed = Math.Min(request.Count, item.Amount);
            long remaining;
            if (removed >= item.Amount)
            {
                items.Remove(item);
                context.Items.Remove(item);
                remaining = 0;
            }
            else
            {
                item.Amount -= removed;
                remaining = item.Amount;
            }

            erased.Add((request.ItemHandle, removed, remaining));
        }

        if (erased.Count == 0)
        {
            return erased;
        }

        await context.SaveChangesAsync();
        return erased;
    }

    /// <summary>
    /// The account id of a character, on the item table's own type: <c>CharacterEntity.AccountId</c> is a
    /// <c>long</c> and <c>ItemEntity.AccountId</c> an <c>int</c>, the type <c>ConnectionInfo.AccountId</c>
    /// carries everywhere else.
    /// </summary>
    private static int AccountIdOf(CharacterEntity character) => Convert.ToInt32(character.AccountId);

    /// <summary>
    /// The storage side of the item table, with the four conditions both references write
    /// (Chihiro/src/Database/Implementation/CharacterDatabase.cpp:93-97 ;
    /// rzu rzgame/src/Database/DB_StorageItem.cpp:7). <c>ItemStorageEntity</c> is the auction house
    /// storage, hence the <c>AuctionId</c>/<c>StorageId</c> conditions: an auction row must not show up
    /// in the counter storage.
    /// </summary>
    private static IQueryable<ItemEntity> StorageRows(TelecasterContext context, int accountId)
        => context.Items.Where(row => row.AccountId == accountId
                                       && row.CharacterId == null
                                       && row.AuctionId == null
                                       && row.StorageId == null);

    private static IQueryable<ItemEntity> DestinationRows(TelecasterContext context, CharacterEntity character,
        int accountId, bool toStorage)
        => toStorage ? StorageRows(context, accountId) : context.Items.Where(row => row.CharacterId == character.Id);
}
