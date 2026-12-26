using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services.Maintenance;

/// <summary>A one-off correction of the characters' items that comes with a migration and needs the resources.</summary>
/// <param name="Migration">The migration it comes with: its name in the table of the finished ones.</param>
public sealed record DataBackfill(string Migration, string Done, Func<TelecasterContext, IItemMatchCatalog, Task<int>> Run);

/// <summary>
/// Runs each backfill once. A migration is finished as soon as its tables are, so its presence never proves that the
/// backfill ended: a server killed between the two would skip it for good. Each one is recorded in <c>DataBackfills</c>, in
/// the transaction that writes its corrections.
/// </summary>
public static class DataBackfills
{
    public static readonly IReadOnlyList<DataBackfill> All =
    [
        new(EtherealDurabilityBackfill.Migration, "Filled the ethereal durability of {Count} items made before the wear",
            EtherealDurabilityBackfill.RunAsync),
        new(SoulstoneEnduranceBackfill.Migration, "Filled the endurance of {Count} items socketed before their stones wore out",
            SoulstoneEnduranceBackfill.RunAsync),
        new(CreatureCardDurabilityBackfill.Migration, "Filled the durability of {Count} creature cards enhanced before they wore out",
            CreatureCardDurabilityBackfill.RunAsync),
        new(ItemBirthBackfill.Migration, "Corrected {Count} items made without the level, the enhancement or the flags of their resource",
            ItemBirthBackfill.RunAsync),
        new(ItemPeriodBackfill.Migration, "Started the period of {Count} items of limited duration", ItemPeriodBackfill.RunAsync),
    ];

    /// <summary>
    /// Before the migrations: the table of the finished backfills. When it is new, those whose migration is already applied
    /// ran with it (they used to run right after it) and are recorded, in the same transaction as the table.
    /// </summary>
    public static async Task PrepareAsync(TelecasterContext telecaster)
    {
        var creator = telecaster.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync()) await creator.CreateAsync();
        var applied = (await telecaster.Database.GetAppliedMigrationsAsync()).ToHashSet();
        var ran = All.Select(backfill => backfill.Migration).Where(applied.Contains).ToArray();
        await telecaster.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await telecaster.Database.BeginTransactionAsync();
            var exists = await telecaster.Database
                .SqlQueryRaw<bool>("SELECT to_regclass('\"DataBackfills\"') IS NOT NULL AS \"Value\"").SingleAsync();
            if (exists) return;
            await telecaster.Database.ExecuteSqlRawAsync(
                "CREATE TABLE \"DataBackfills\" (\"Migration\" text PRIMARY KEY, \"FinishedOn\" timestamptz NOT NULL DEFAULT now())");
            foreach (var migration in ran) await RecordAsync(telecaster, migration);
            await transaction.CommitAsync();
        });
    }

    /// <summary>After the migrations: what was never finished, each in its own transaction.</summary>
    public static async Task RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog, Action<string, int> done,
        IReadOnlyList<DataBackfill> backfills = null)
    {
        var finished = await telecaster.Database.SqlQueryRaw<string>("SELECT \"Migration\" AS \"Value\" FROM \"DataBackfills\"")
            .ToListAsync();
        foreach (var backfill in (backfills ?? All).Where(backfill => !finished.Contains(backfill.Migration)))
        {
            var count = await telecaster.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                telecaster.ChangeTracker.Clear();
                await using var transaction = await telecaster.Database.BeginTransactionAsync();
                var corrected = await backfill.Run(telecaster, catalog);
                await RecordAsync(telecaster, backfill.Migration);
                await transaction.CommitAsync();
                return corrected;
            });
            done(backfill.Done, count);
        }
    }

    private static Task RecordAsync(TelecasterContext telecaster, string migration) =>
        telecaster.Database.ExecuteSqlAsync($"INSERT INTO \"DataBackfills\" (\"Migration\") VALUES ({migration})");

    /// <summary>
    /// Corrects the items of a query a few thousand at a time, so that a populated server does not hold its whole table in
    /// memory. <paramref name="correct"/> answers whether it changed the item.
    /// </summary>
    public static async Task<int> CorrectAsync(TelecasterContext telecaster, IQueryable<ItemEntity> items,
        Func<ItemEntity, bool> correct, int batch = 5000)
    {
        var (corrected, last) = (0, 0L);
        while (true)
        {
            var after = last;
            var page = await items.Where(item => item.Id > after).OrderBy(item => item.Id).Take(batch).ToListAsync();
            if (page.Count == 0) return corrected;
            corrected += page.Count(correct);
            last = page[^1].Id;
            await telecaster.SaveChangesAsync();
            telecaster.ChangeTracker.Clear();
        }
    }
}
