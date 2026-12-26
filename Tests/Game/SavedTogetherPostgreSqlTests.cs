using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>What takes several saves, and is kept or lost whole: only a real database has the transaction.</summary>
[TestFixture, NeedsPostgres]
public class SavedTogetherPostgreSqlTests
{
    private const int CardId = 540014, SummonId = 2101;
    private TestPostgres _database;
    private DbContextOptions<TelecasterContext> _options;

    [SetUp]
    public async Task CreateDatabase()
    {
        _database = await TestPostgres.CreateAsync();
        // With the retries of the host, whose strategy refuses a transaction opened outside it.
        _options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseNpgsql(_database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).Options;
        await using var db = new TelecasterContext(_options);
        await db.Database.MigrateAsync();
        db.Characters.Add(new CharacterEntity
        {
            AccountId = 4, AccountName = "A", CharacterName = "Ana",
            Items = new List<ItemEntity> { new() { ItemResourceId = CardId, Amount = 2, Idx = 1 } }
        });
        await db.SaveChangesAsync();
    }

    [TearDown]
    public async Task DropDatabase() => await _database.DisposeAsync();

    [Test]
    public async Task The_roles_of_the_staff_are_read_at_once()
    {
        var service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), NullLogger<CharacterService>.Instance);
        await service.SavePermissionAsync("Ana", 80);

        (await service.GetPermissionsAsync(new[] { "Ana", "Nobody" })).Should().Equal(new Dictionary<string, int> { ["Ana"] = 80 });
    }

    [Test]
    public async Task A_taming_whose_creature_is_not_saved_gives_the_card_back()
    {
        var service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), NullLogger<CharacterService>.Instance);
        long card;
        await using (var db = new TelecasterContext(_options))
        {
            card = (await db.Items.SingleAsync()).Id;
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Summons" ADD CONSTRAINT refuse CHECK ("Lv" < 0)""");
        }

        await FluentActions.Awaiting(() => service.CommitTamingAsync("Ana", card, true, SummonId, "RossParr", 300, 100))
            .Should().ThrowAsync<DbUpdateException>();
        await using (var db = new TelecasterContext(_options))
        {
            (await db.Items.SingleAsync()).Amount.Should().Be(2);
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Summons" DROP CONSTRAINT refuse""");
        }

        var tamed = await service.CommitTamingAsync("Ana", card, true, SummonId, "RossParr", 300, 100);

        tamed.RemainingAmount.Should().Be(1);
        await using (var db = new TelecasterContext(_options))
        {
            (await db.Items.CountAsync()).Should().Be(2);
            (await db.Summons.SingleAsync()).CardItemId.Should().Be(tamed.NewCard.Id);
        }
    }
}
