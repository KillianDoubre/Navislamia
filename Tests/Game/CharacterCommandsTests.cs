using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class CharacterCommandsTests
{
    [TestCase("New", false)] [TestCase("Newname", true)]
    [TestCase("Newname12345678901", true)] [TestCase("Newname123456789012", false)]
    [TestCase("Bad_Name", false)] [TestCase("Bad Name", false)] [TestCase("Élodie", false)]
    public void Name_validation_matches_the_current_ascii_transport(string name, bool allowed)
        => CharacterNameRules.Valid(name).Should().Be(allowed);

    [Test]
    public async Task Rename_is_persisted_free_once_and_rejects_duplicates_invalid_case_and_banned_words()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new TelecasterContext(options))
        {
            db.Characters.AddRange(new CharacterEntity { Id = 1, CharacterName = "Original" },
                new CharacterEntity { Id = 2, CharacterName = "Existing" });
            db.AuctionListings.AddRange(
                new AuctionListingEntity { Id = 10, SellerId = 1, SellerName = "Original", HighestBidderId = 2, HighestBidderName = "Existing" },
                new AuctionListingEntity { Id = 11, SellerId = 2, SellerName = "Existing", HighestBidderId = 1, HighestBidderName = "Original" });
            await db.SaveChangesAsync();
        }
        var banned = A.Fake<IBannedWordsRepository>();
        A.CallTo(() => banned.ContainsBannedWord("Banned")).Returns(true);
        var service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>(), bannedWords: banned);
        (await service.RenameCharacterAsync("Original", "Original")).Should().Be(ResultCode.AlreadyExist);
        (await service.RenameCharacterAsync("Original", "Existing")).Should().Be(ResultCode.AlreadyExist);
        (await service.RenameCharacterAsync("Original", "renamed")).Should().Be(ResultCode.InvalidText);
        (await service.RenameCharacterAsync("Original", "Banned")).Should().Be(ResultCode.InvalidText);
        (await service.RenameCharacterAsync("Original", "Renamed")).Should().Be(ResultCode.Success);
        (await service.RenameCharacterAsync("Renamed", "Another")).Should().Be(ResultCode.AccessDenied);
        await using var verify = new TelecasterContext(options);
        var saved = await verify.Characters.SingleAsync(c => c.Id == 1);
        saved.CharacterName.Should().Be("Renamed"); saved.WasNameChanged.Should().BeTrue();
        (await verify.AuctionListings.FindAsync(10L))!.SellerName.Should().Be("Renamed");
        (await verify.AuctionListings.FindAsync(10L))!.HighestBidderName.Should().Be("Existing");
        (await verify.AuctionListings.FindAsync(11L))!.HighestBidderName.Should().Be("Renamed");
        (await verify.AuctionListings.FindAsync(11L))!.SellerName.Should().Be("Existing");
        (await service.SaveChatBlockTimeAsync("Renamed", 120)).Should().BeTrue();
        await verify.Entry(saved).ReloadAsync(); saved.ChatBlockTime.Should().Be(120);
    }

    [Test]
    public async Task A_role_being_read_at_the_entry_is_applied_before_another_is_written()
    {
        var (_, service) = Saved(new CharacterEntity { Id = 1, CharacterName = "Ana", Permission = 80 });
        using var applying = new SemaphoreSlim(0);
        using var goOn = new SemaphoreSlim(0);
        var session = -1;

        var entry = Task.Run(() => service.RefreshPermissionAsync("Ana", permission =>
        {
            applying.Release();
            goOn.Wait();
            session = permission;
        }));
        await applying.WaitAsync();
        var demotion = Task.Run(() => service.SavePermissionAsync("Ana", 0));
        (await Task.WhenAny(demotion, Task.Delay(200))).Should().NotBe(demotion, "the entry has not applied what it read");
        goOn.Release();
        await entry;
        (await demotion).Should().BeTrue();

        session.Should().Be(80, "/setrole then finds the session and corrects it");
        await service.RefreshPermissionAsync("Ana", permission => session = permission);
        session.Should().Be(0);
        (await service.GetPermissionsAsync(new[] { "Ana", "Nobody" })).Should().Equal(new Dictionary<string, int> { ["Ana"] = 0 });
        await service.RefreshPermissionAsync("Nobody", permission => session = 100);
        session.Should().Be(0, "a name nobody has, as during a renaming, changes nothing");
    }

    [Test]
    public async Task Only_the_worn_pieces_holding_a_stone_lose_endurance_and_never_below_zero()
    {
        var (options, service) = Saved(new CharacterEntity
        {
            Id = 1, CharacterName = "Ana", Items = new List<ItemEntity>
            {
                new() { Id = 10, ItemResourceId = 1, Endurance = 50, SocketItemIds = new long[] { 805401, 0, 0, 0 } },
                new() { Id = 11, ItemResourceId = 1, Endurance = 5, SocketItemIds = new long[] { 805401, 0, 0, 0 } },
                new() { Id = 12, ItemResourceId = 1, Endurance = 50, SocketItemIds = new long[4] },
                new() { Id = 13, ItemResourceId = 1, Endurance = 0, SocketItemIds = new long[] { 805401, 0, 0, 0 } },
                new() { Id = 14, ItemResourceId = 1, Endurance = 50, SocketItemIds = new long[] { 805401, 0, 0, 0 } }
            }
        });

        var worn = await service.ConsumeEnduranceAsync("Ana", new long[] { 10, 11, 12, 13, 14, 15 }, item => item.Id == 14 ? 0 : 20);

        worn.Select(w => (w.Item.Id, w.Before, w.Item.Endurance)).Should().BeEquivalentTo(new[] { (10L, 50, 30), (11L, 5, 0) });
        await using var db = new TelecasterContext(options);
        (await db.Items.OrderBy(i => i.Id).Select(i => i.Endurance).ToListAsync()).Should().Equal(30, 0, 50, 0, 50);
        (await service.ConsumeEnduranceAsync("Nobody", new long[] { 10 }, _ => 20)).Should().BeEmpty();
    }

    [Test]
    public async Task A_flag_is_removed_by_its_whole_name()
    {
        var (options, service) = Saved(new CharacterEntity { Id = 1, CharacterName = "Ana", FlagList = new[] { "reset:1", "reset_count:3", "rx:6650" } });

        (await service.RemoveFlagAsync("Ana", "reset")).Should().BeTrue();
        (await service.RemoveFlagAsync("Nobody", "reset")).Should().BeFalse();

        await using var db = new TelecasterContext(options);
        (await db.Characters.SingleAsync()).FlagList.Should().Equal("reset_count:3", "rx:6650");
    }

    [Test]
    public async Task A_new_character_receives_the_starting_items_of_its_race_and_no_other_takes_its_name()
    {
        var starters = A.Fake<IStarterItemsRepository>();
        A.CallTo(() => starters.GetStarterItemsByJobAsync(Race.Deva)).Returns(new[]
            { new StarterItemsEntity { ItemId = 601001, Level = 1, Enhancement = 2, Amount = 30, ValidForSeconds = 3600 } });
        var (options, service) = Saved(new CharacterEntity { Id = 1, CharacterName = "Ana" }, starters);

        (await service.CreateCharacterAsync(new CharacterEntity { CharacterName = "Ana", Race = (int)Race.Deva }, true)).Should().BeNull();
        await service.CreateCharacterAsync(new CharacterEntity { CharacterName = "Eva", Race = (int)Race.Deva }, true);
        await service.CreateCharacterAsync(new CharacterEntity { CharacterName = "Zoe", Race = (int)Race.Deva });

        await using var db = new TelecasterContext(options);
        var given = await db.Items.Include(i => i.Character).SingleAsync();
        (given.Character.CharacterName, given.ItemResourceId, given.Level, given.Enhance, given.Amount)
            .Should().Be(("Eva", 601001L, 1u, 2u, 30L));
        given.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddHours(1), TimeSpan.FromMinutes(1), "its hour runs from its birth");
        given.RemainingTime.Should().Be(0, "the clock of an hour that always runs");
        (await db.Characters.CountAsync()).Should().Be(3);
    }

    private static (DbContextOptions<TelecasterContext>, CharacterService) Saved(CharacterEntity character, IStarterItemsRepository starters = null)
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using (var db = new TelecasterContext(options))
        {
            db.Characters.Add(character);
            db.SaveChanges();
        }

        return (options, new CharacterService(starters ?? A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>()));
    }
}
