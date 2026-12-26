using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;

namespace Tests.Game;

/// <summary>The pass of the Hidden Village: per account, added up, and shown for as long as it lasts.</summary>
[TestFixture]
public class HiddenVillagePassTests
{
    private const int Day = 86_400, Pass = 910000;
    private static readonly DateTime Start = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Clock : TimeProvider
    {
        public DateTime Now = Start;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    private readonly DbContextOptions<TelecasterContext> _options = new DbContextOptionsBuilder<TelecasterContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
    private Clock _clock = null!;
    private ICharacterService _characters = null!;
    private ISkillCastService _states = null!;
    private HiddenVillagePassService _service = null!;

    [SetUp]
    public async Task SetUp()
    {
        await using (var db = new TelecasterContext(_options)) await db.Database.EnsureDeletedAsync();
        _clock = new Clock();
        _characters = A.Fake<ICharacterService>();
        A.CallTo(() => _characters.KeepOneUntilAsync(A<string>._, A<int>._, A<DateTime>._)).ReturnsLazily(
            (string _, int code, DateTime end) => Task.FromResult((new ItemEntity
                { Id = 5, ItemResourceId = code, Amount = 1, ExpiresAt = end, SocketItemIds = new long[4] }, new uint[] { 9 })));
        _states = A.Fake<ISkillCastService>();
        var items = A.Fake<IItemMatchCatalog>();
        var fields = new ItemMatchFields { Birth = new ItemBirthFields { Period = 30 * Day } };
        A.CallTo(() => items.TryGetFields(Pass, out fields)).Returns(true);
        _service = new HiddenVillagePassService(_options, _characters, _states, items, _clock);
    }

    private static GameClient Player(uint handle, int account)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.CharacterName, info.AccountId) = (handle, "P" + handle, account);
        return client;
    }

    private async Task<DateTime> EndAsync(int account)
    {
        await using var db = new TelecasterContext(_options);
        return (await db.AccountPasses.SingleAsync(pass => pass.AccountId == account)).ExpiresAt;
    }

    [Test]
    public async Task Two_passes_add_up_and_an_old_one_does_not_count()
    {
        var client = Player(1, 7);
        (await _service.ExtendAsync(client, Pass)).Should().BeTrue();
        (await EndAsync(7)).Should().Be(Start.AddDays(30));
        A.CallTo(() => _states.ApplyState(client, 9004, 1, 30u * Day * 100)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _characters.KeepOneUntilAsync("P1", 910023, Start.AddDays(30))).MustHaveHappenedOnceExactly();

        _clock.Now = Start.AddDays(10);
        await _service.ExtendAsync(client, Pass);
        (await EndAsync(7)).Should().Be(Start.AddDays(60));

        _clock.Now = Start.AddDays(100);
        await _service.ExtendAsync(client, Pass);
        (await EndAsync(7)).Should().Be(Start.AddDays(130));

        (await _service.ExtendAsync(client, 12345)).Should().BeFalse("an item without a period is no pass");
    }

    [Test]
    public async Task A_long_pass_is_shown_200_days_at_a_time()
    {
        var client = Player(1, 7);
        for (var i = 0; i < 8; i++) await _service.ExtendAsync(client, Pass);
        (await EndAsync(7)).Should().Be(Start.AddDays(240));
        A.CallTo(() => _states.ApplyState(client, 9004, 1, 200u * Day * 100)).MustHaveHappened();
        A.CallTo(() => _states.ApplyState(client, 9004, 1, A<uint>.That.Matches(ticks => ticks > 200u * Day * 100))).MustNotHaveHappened();
    }

    [Test]
    public async Task Every_character_of_the_account_has_it_at_login_until_it_ends()
    {
        await _service.ExtendAsync(Player(1, 7), Pass);
        var (second, stranger) = (Player(2, 7), Player(3, 8));
        _clock.Now = Start.AddDays(29);
        await _service.OnWorldEntryAsync(second);
        await _service.OnWorldEntryAsync(stranger);
        A.CallTo(() => _states.ApplyState(second, 9004, 1, (uint)Day * 100)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _states.ApplyState(stranger, A<int>._, A<int>._, A<uint>._)).MustNotHaveHappened();
        ((StorageTestHarness.FrameConnection)second.Connection).Sent.Should().HaveCount(2, "a second ticket goes, the one kept is shown");

        _clock.Now = Start.AddDays(31);
        var late = Player(4, 7);
        await _service.OnWorldEntryAsync(late);
        A.CallTo(() => _states.ApplyState(late, A<int>._, A<int>._, A<uint>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task One_ticket_is_kept_whatever_was_in_the_bag()
    {
        await using (var db = new TelecasterContext(_options))
        {
            db.Characters.Add(new CharacterEntity
            {
                Id = 1, CharacterName = "Holder", Items = new List<ItemEntity>
                {
                    new() { Id = 11, ItemResourceId = 910023, Amount = 3, Idx = 1, SocketItemIds = new long[4] },
                    new() { Id = 12, ItemResourceId = 910023, Amount = 1, Idx = 2, SocketItemIds = new long[4] }
                }
            });
            db.Characters.Add(new CharacterEntity { Id = 2, CharacterName = "Empty", Items = new List<ItemEntity>() });
            await db.SaveChangesAsync();
        }

        var characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>());
        var end = Start.AddDays(30);
        var (kept, removed) = await characters.KeepOneUntilAsync("Holder", 910023, end);
        (kept.Id, kept.Amount, kept.ExpiresAt).Should().Be((11L, 1L, end));
        removed.Should().Equal(12u);

        var (born, none) = await characters.KeepOneUntilAsync("Empty", 910023, end);
        (born.Amount, born.ExpiresAt, born.Idx).Should().Be((1L, end, 1));
        none.Should().BeEmpty();
        (await characters.KeepOneUntilAsync("Nobody", 910023, end)).Item.Should().BeNull();
    }
}
