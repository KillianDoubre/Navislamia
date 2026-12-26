using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;
using Serilog;

namespace Navislamia.Game.DataAccess.Repositories;

/// <summary>
/// Writes the places of items read untracked, in the bag or in the storage: one statement whatever their number, where
/// saving tracked rows takes one <c>UPDATE</c> per item.
/// </summary>
internal static class ItemPlaces
{
    public static async Task SaveAsync(TelecasterContext context, IReadOnlyCollection<ItemEntity> moved)
    {
        if (moved.Count == 0)
        {
            return;
        }

        var ids = moved.Select(item => item.Id).ToArray();
        if (!context.Database.IsRelational())
        {
            // The in-memory provider of the tests runs no SQL.
            foreach (var item in await context.Items.Where(item => ids.Contains(item.Id)).ToListAsync())
            {
                item.Idx = moved.First(place => place.Id == item.Id).Idx;
            }

            await context.SaveChangesAsync();
            return;
        }

        var places = moved.Select(item => item.Idx).ToArray();
        await context.Database.ExecuteSqlAsync($"""
            UPDATE "Items" AS item SET "Idx" = moved.place, "ModifiedOn" = {DateTime.UtcNow}
            FROM unnest({ids}, {places}) AS moved(id, place)
            WHERE item."Id" = moved.id
            """);
    }

    /// <summary>A place an item left: in the bag of a character, or in the storage of an account.</summary>
    public readonly record struct Emptied(long? CharacterId, int? AccountId, int Place);

    /// <summary>The place this item leaves with the save about to happen; null when it stays or had none.</summary>
    public static Emptied? PlaceLeft(EntityEntry entry, ItemEntity item)
    {
        if (entry.State is not (EntityState.Deleted or EntityState.Modified))
        {
            return null;
        }

        var before = entry.OriginalValues;
        var characterId = before.GetValue<long?>(nameof(ItemEntity.CharacterId));
        var accountId = characterId is null && before.GetValue<int?>(nameof(ItemEntity.AuctionId)) is null
            && before.GetValue<int?>(nameof(ItemEntity.StorageId)) is null
            ? before.GetValue<int?>(nameof(ItemEntity.AccountId)) : null;
        if (characterId is null && accountId is null)
        {
            return null;
        }

        if (entry.State == EntityState.Deleted)
        {
            // Among the others as they are now: the world entry may have numbered the whole bag in the same save.
            return item.Idx < InventoryArrange.FirstIndex ? null : new Emptied(characterId, accountId, item.Idx);
        }

        var stays = item.CharacterId == characterId
            && (characterId is not null || item.AccountId == accountId && item.AuctionId is null && item.StorageId is null);
        var place = before.GetValue<int>(nameof(ItemEntity.Idx));
        return stays || place < InventoryArrange.FirstIndex ? null : new Emptied(characterId, accountId, place);
    }

    /// <summary>
    /// The items behind each place that emptied move up by one, like the official <c>StructInventory::pop</c> and the
    /// client's <c>_onEraseItem</c>: one statement per bag, whatever the number of items behind.
    /// </summary>
    public static async Task CloseGapsAsync(TelecasterContext context, IReadOnlyCollection<Emptied> emptied)
    {
        foreach (var list in emptied.GroupBy(place => (place.CharacterId, place.AccountId)))
        {
            try
            {
                await CloseGapsAsync(context, list.Key.CharacterId, list.Key.AccountId, list.Select(place => place.Place).ToArray());
            }
            catch (Exception exception) when (context.Database.CurrentTransaction is null)
            {
                // The operation is saved and stands; the bag is numbered again at the next world entry or sort.
                Log.ForContext(typeof(ItemPlaces)).Error(exception, "Could not close the gaps of character {character}, account {account}",
                    list.Key.CharacterId, list.Key.AccountId);
            }
        }
    }

    private static async Task CloseGapsAsync(TelecasterContext context, long? characterId, int? accountId, int[] gaps)
    {
        var first = gaps.Min();
        var behind = (characterId is not null
            ? context.Items.Where(item => item.CharacterId == characterId)
            : context.Items.Where(item => item.AccountId == accountId && item.CharacterId == null && item.AuctionId == null
                                          && item.StorageId == null)).Where(item => item.Idx > first);
        if (!context.Database.IsRelational())
        {
            // The in-memory provider of the tests has no bulk update.
            foreach (var item in await behind.ToListAsync())
            {
                item.Idx -= gaps.Count(gap => gap < item.Idx);
            }

            await context.SaveChangesAsync();
            return;
        }

        await behind.ExecuteUpdateAsync(set => set.SetProperty(item => item.Idx,
            item => item.Idx - gaps.Count(gap => gap < item.Idx)));

        // The rows this unit of work holds were not told of the bulk update, and the caller may send them.
        foreach (var entry in context.ChangeTracker.Entries<ItemEntity>())
        {
            var item = entry.Entity;
            if (item.DeletedOn is not null || item.Idx <= first || item.CharacterId != characterId
                || characterId is null && (item.AccountId != accountId || item.AuctionId is not null || item.StorageId is not null))
            {
                continue;
            }

            var index = entry.Property(row => row.Idx);
            var place = index.CurrentValue - gaps.Count(gap => gap < index.CurrentValue);
            index.OriginalValue = place;
            index.CurrentValue = place;
        }
    }
}
