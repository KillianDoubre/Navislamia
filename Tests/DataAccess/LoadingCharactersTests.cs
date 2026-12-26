using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Stats;
using Tests.Game;

namespace Tests.DataAccess;

/// <summary>What loading a character reads and writes: the lobby takes what is worn, a row keeps no empty array, a burst of
/// title requests is one evaluation.</summary>
[TestFixture]
public class LoadingCharactersTests
{
    private static DbContextOptions<TelecasterContext> NewDatabase(params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false))
            .AddInterceptors(interceptors).Options;

    private static ItemEntity Item(long id, int place, ItemWearType wear = ItemWearType.None, long[]? sockets = null) => new()
    {
        Id = id, CharacterId = 1, ItemResourceId = 100 + id, Amount = 1, Idx = place, WearInfo = wear, SocketItemIds = sockets
    };

    [Test]
    public async Task The_lobby_reads_what_is_worn_and_leaves_the_places_of_the_bag()
    {
        var options = NewDatabase();
        await using (var db = new TelecasterContext(options))
        {
            // Without a level: the load repairs the character and saves, the moment a partial bag would be numbered.
            db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Loaded", AccountName = "account", Race = (int)Race.Gaia });
            db.Items.AddRange(Item(1, 1), Item(2, 2, ItemWearType.Armor), Item(3, 3), Item(4, 4, ItemWearType.Weapon));
            await db.SaveChangesAsync();
        }

        var service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>());
        var character = (await service.GetCharactersByAccountNameAsync("account", true)).Single();

        character.Lv.Should().Be(1, "the repair was made");
        character.Items.Select(item => item.Id).Should().BeEquivalentTo(new[] { 2L, 4L });
        await using var after = new TelecasterContext(options);
        (await after.Items.OrderBy(item => item.Id).Select(item => item.Idx).ToArrayAsync()).Should().Equal(1, 2, 3, 4);
    }

    [Test]
    public async Task An_item_without_stone_nor_option_stores_no_array()
    {
        var options = NewDatabase();
        await using (var db = new TelecasterContext(options))
        {
            db.Items.AddRange(Item(1, 1, sockets: new long[4]), Item(2, 2, sockets: new long[] { 0, 7, 0, 0 }));
            await db.SaveChangesAsync();
        }

        await using (var db = new TelecasterContext(options))
        {
            var bare = await db.Items.AsNoTracking().SingleAsync(item => item.Id == 1);
            bare.SocketItemIds.Should().BeNull();
            bare.RandomOptionTypes.Should().BeNull();
            bare.RandomOptionVars.Should().BeNull();
            bare.RandomOptionValues.Should().BeNull();

            // The stone taken out: the row goes back to nothing.
            var stone = await db.Items.SingleAsync(item => item.Id == 2);
            stone.SocketItemIds.Should().Equal(0, 7, 0, 0);
            stone.SocketItemIds = new long[4];
            await db.SaveChangesAsync();
        }

        await using var after = new TelecasterContext(options);
        (await after.Items.AsNoTracking().SingleAsync(item => item.Id == 2)).SocketItemIds.Should().BeNull();
    }

    private sealed class CountedSaves : SaveChangesInterceptor
    {
        public int Count;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken token = default)
        {
            Interlocked.Increment(ref Count);
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task Titles_asked_together_are_evaluated_once_or_twice()
    {
        var saves = new CountedSaves();
        var options = NewDatabase(saves);
        await using (var db = new TelecasterContext(options))
        {
            db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Loaded" });
            await db.SaveChangesAsync();
        }

        var catalog = new TitleCatalog(new ProgressionResources
        {
            Titles = Array.Empty<TitleResource>(), ConditionTypes = Array.Empty<TitleConditionType>(), Conditions = Array.Empty<TitleCondition>()
        });
        var gate = new CharacterGate();
        var service = new TitleService(options, gate, catalog, A.Fake<IStatService>());
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 77; info.CharacterName = "Loaded";

        saves.Count = 0;
        var release = new TaskCompletionSource();
        var busy = gate.RunAsync("Loaded", async () => { await release.Task; return true; });
        var asked = Enumerable.Range(0, 10).Select(_ => service.RefreshAsync(client)).ToArray();
        release.SetResult();
        await Task.WhenAll(asked.Append(busy));
        saves.Count.Should().BeInRange(1, 2);

        // Asked later, it is evaluated again.
        var before = saves.Count;
        await service.RefreshAsync(client);
        saves.Count.Should().Be(before + 1);
    }
}
