using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Npgsql;

namespace Tests.DataAccess;

/// <summary>Version0035 over the rows an older server wrote, up, down and up again.</summary>
[TestFixture, NeedsPostgres]
public class ReadIndexesMigrationTests
{
    private const string Before = "20261225100000_Version0034_AccountPasses";

    private TestPostgres _database = null!;
    private DbContextOptions<TelecasterContext> _options = null!;

    [SetUp]
    public async Task CreateDatabase()
    {
        _database = await TestPostgres.CreateAsync();
        _options = new DbContextOptionsBuilder<TelecasterContext>().UseNpgsql(_database.ConnectionString).Options;
        await MigrateAsync(Before);
    }

    [TearDown]
    public async Task DropDatabase() => await _database.DisposeAsync();

    private async Task MigrateAsync(string? target = null)
    {
        await using var db = new TelecasterContext(_options);
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<string?> IndexAsync(string name)
    {
        await using var db = new TelecasterContext(_options);
        return await db.Database.SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = {name}").SingleOrDefaultAsync();
    }

    private async Task AddCharactersAsync(params string[] names)
    {
        await using var db = new TelecasterContext(_options);
        foreach (var name in names)
        {
            var row = new CharacterEntity { CharacterName = name, AccountName = name };
            foreach (var property in typeof(CharacterEntity).GetProperties().Where(p => p.CanWrite && p.PropertyType.IsArray && p.GetValue(row) is null))
                property.SetValue(row, Array.CreateInstance(property.PropertyType.GetElementType()!, 0));
            row.ClientInfo ??= "";
            db.Characters.Add(row);
        }

        await db.SaveChangesAsync();
    }

    [Test]
    public async Task The_items_lose_their_empty_arrays_and_a_name_is_unique_whatever_its_case()
    {
        await AddCharactersAsync("Alpha", "Beta");
        await using (var db = new TelecasterContext(_options))
        {
            db.Items.AddRange(Enumerable.Range(1, 3).Select(i => new ItemEntity { ItemResourceId = i, Amount = 1, Idx = i }));
            await db.SaveChangesAsync();
            // As the server before wrote them.
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE "Items" SET "SocketItemIds" = ARRAY[0,0,0,0]::bigint[], "RandomOptionTypes" = '{{}}', "RandomOptionVars" = '{{}}', "RandomOptionValues" = '{{}}';
                UPDATE "Items" SET "SocketItemIds" = ARRAY[0,9,0,0]::bigint[], "RandomOptionTypes" = ARRAY[96] WHERE "ItemResourceId" = 2;
                """);
        }

        await MigrateAsync();
        await using (var db = new TelecasterContext(_options))
        {
            var items = await db.Items.AsNoTracking().OrderBy(i => i.ItemResourceId).ToArrayAsync();
            items[0].SocketItemIds.Should().BeNull();
            items[0].RandomOptionTypes.Should().BeNull();
            items[1].SocketItemIds.Should().Equal(0, 9, 0, 0);
            items[1].RandomOptionTypes.Should().Equal(96);
            items[1].RandomOptionValues.Should().BeNull();
        }

        (await IndexAsync("IX_Characters_LowerName")).Should().StartWith("CREATE UNIQUE INDEX");
        (await IndexAsync("IX_Items_CharacterId")).Should().BeNull();
        (await IndexAsync("IX_Items_Worn")).Should().Contain("WHERE");
        var twin = () => AddCharactersAsync("ALPHA");
        await twin.Should().ThrowAsync<DbUpdateException>();
        using (var repository = new CharacterRepository(_options))
            (await repository.CharacterExistsAsync("aLpHa")).Should().BeTrue();

        await MigrateAsync(Before);
        (await IndexAsync("IX_Characters_LowerName")).Should().BeNull();
        (await IndexAsync("IX_Items_CharacterId")).Should().NotBeNull();
        await MigrateAsync();
    }

    [Test]
    public async Task Two_characters_that_already_share_a_name_do_not_stop_the_server()
    {
        await AddCharactersAsync("Alpha", "ALPHA");
        await MigrateAsync();
        (await IndexAsync("IX_Characters_LowerName")).Should().StartWith("CREATE INDEX");
    }
}
