using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Maintenance;

namespace Tests.DataAccess;

[TestFixture, NeedsPostgres]
public class DataBackfillsPostgreSqlTests
{
    private TestPostgres _database;

    [SetUp]
    public async Task CreateDatabase() => _database = await TestPostgres.CreateAsync(create: false);

    [TearDown]
    public async Task DropDatabase() => await _database.DisposeAsync();

    private TelecasterContext Open() => new(new DbContextOptionsBuilder<TelecasterContext>()
        .UseNpgsql(_database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options);

    [Test]
    public async Task A_backfill_interrupted_before_its_end_runs_again_and_a_finished_one_never_does()
    {
        var runs = new List<string>();
        var broken = true;
        DataBackfill[] backfills =
        [
            new("first", "", async (db, _) =>
            {
                runs.Add("first");
                return await db.Items.CountAsync();
            }),
            new("second", "", async (db, _) =>
            {
                runs.Add("second");
                var corrected = await DataBackfills.CorrectAsync(db, db.Items, item => { item.Endurance = 7; return true; }, batch: 2);
                return broken ? throw new InvalidOperationException("the server stops here") : corrected;
            }),
        ];
        await using (var db = Open())
        {
            await DataBackfills.PrepareAsync(db);
            await db.Database.MigrateAsync();
            db.Items.AddRange(Enumerable.Range(0, 5).Select(_ => new ItemEntity { ItemResourceId = 1, Amount = 1 }));
            await db.SaveChangesAsync();
            await FluentActions.Awaiting(() => DataBackfills.RunAsync(db, A.Fake<IItemMatchCatalog>(), (_, _) => { }, backfills))
                .Should().ThrowAsync<InvalidOperationException>();
        }

        await using (var db = Open())
        {
            (await db.Items.CountAsync(item => item.Endurance == 7)).Should().Be(0, "nothing of it was kept");
            broken = false;
            var counts = new List<int>();
            await DataBackfills.PrepareAsync(db);
            await DataBackfills.RunAsync(db, A.Fake<IItemMatchCatalog>(), (_, count) => counts.Add(count), backfills);
            await DataBackfills.RunAsync(db, A.Fake<IItemMatchCatalog>(), (_, count) => counts.Add(count), backfills);
            counts.Should().Equal(5);
            (await db.Items.CountAsync(item => item.Endurance == 7)).Should().Be(5);
        }

        runs.Should().Equal("first", "second", "second");
    }

    [Test]
    public async Task A_database_migrated_before_the_table_existed_is_left_alone()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        db.Items.Add(new ItemEntity { ItemResourceId = 1, Amount = 1, EtherealDurability = 0 });
        await db.SaveChangesAsync();

        await DataBackfills.PrepareAsync(db);
        await DataBackfills.RunAsync(db, A.Fake<IItemMatchCatalog>(), (done, _) => Assert.Fail(done));
    }
}
