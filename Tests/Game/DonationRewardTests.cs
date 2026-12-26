using System.Buffers.Binary;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>The wings the ten best donors of a month take at the altar during the next one.</summary>
[TestFixture]
public class DonationRewardTests
{
    private const int Period = 202611;
    private readonly DbContextOptions<TelecasterContext> _options = new DbContextOptionsBuilder<TelecasterContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
    private readonly ICharacterService _characters = A.Fake<ICharacterService>();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task<(DonationRewardService Service, Clock Clock)> BuildAsync()
    {
        await using var db = new TelecasterContext(_options);
        await db.Database.EnsureDeletedAsync();
        // Donor 1 gives the most, donor 12 the least; 13 gave under the least score of a month without rivals.
        for (var i = 1; i <= 12; i++)
        {
            db.Characters.Add(new CharacterEntity { Id = i, CharacterName = "D" + i });
            db.DonationScores.Add(new DonationScoreEntity { CharacterId = i, Period = Period, Score = 1000m - i });
        }

        db.DonationScores.Add(new DonationScoreEntity { CharacterId = 12, Period = Period + 1, Score = 9000m });
        await db.SaveChangesAsync();
        A.CallTo(() => _characters.AddItemUntilAsync(A<string>._, A<int>._, A<DateTime>._)).ReturnsLazily(
            (string _, int code, DateTime end) => Task.FromResult(new ItemEntity { Id = 5, ItemResourceId = code, Amount = 1, ExpiresAt = end }));
        var clock = new Clock();
        return (new DonationRewardService(_options, _characters, new CharacterGate(), time: clock), clock);
    }

    private static GameClient Donor(uint id)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.CharacterName) = (id, "D" + id);
        return client;
    }

    private static List<byte[]> Sent(GameClient client) => ((StorageTestHarness.FrameConnection)client.Connection).Sent;
    private static bool Notified(GameClient client) => Sent(client).Any(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 3000);

    [TestCase(1u, 3630024)] [TestCase(2u, 3630023)] [TestCase(3u, 3630022)] [TestCase(4u, 3630021)] [TestCase(10u, 3630021)]
    public async Task A_rank_has_its_wings_until_the_next_settlement(uint donor, int wings)
    {
        var (service, clock) = await BuildAsync();
        var client = Donor(donor);
        await service.AnnounceAsync(client);
        Encoding.ASCII.GetString(Sent(client).Single()).Should().Contain("@6748");

        await service.GiveAsync(client, 99);

        Notified(client).Should().BeTrue();
        var end = DonationRewardService.SettlementOf(clock.Now).End;
        TimeZoneInfo.ConvertTimeFromUtc(end, TimeZoneInfo.Local).Should().Be(new DateTime(2027, 1, 1));
        A.CallTo(() => _characters.AddItemUntilAsync("D" + donor, wings, end)).MustHaveHappenedOnceExactly();
        Sent(client).Clear();
        await service.GiveAsync(client, 99);
        await service.AnnounceAsync(client);
        Sent(client).Should().BeEmpty("the wings are given once");
        A.CallTo(() => _characters.AddItemUntilAsync("D" + donor, A<int>._, A<DateTime>._)).MustHaveHappenedOnceExactly();
    }

    [TestCase(11u)] [TestCase(12u)] [TestCase(40u)]
    public async Task Nobody_else_gets_any(uint donor)
    {
        var (service, _) = await BuildAsync();
        var client = Donor(donor);
        await service.AnnounceAsync(client);
        await service.GiveAsync(client, 99);
        Sent(client).Should().BeEmpty();
        A.CallTo(() => _characters.AddItemUntilAsync("D" + donor, A<int>._, A<DateTime>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_reward_that_could_not_be_given_waits_for_the_next_visit()
    {
        var (service, clock) = await BuildAsync();
        var client = Donor(1);
        A.CallTo(() => _characters.AddItemUntilAsync("D1", A<int>._, A<DateTime>._)).Throws(new InvalidOperationException("full")).Once();
        await service.GiveAsync(client, 99);
        Sent(client).Should().BeEmpty();

        await service.GiveAsync(client, 99);
        Notified(client).Should().BeTrue();

        var late = Donor(2);
        clock.Now = new DateTimeOffset(DonationRewardService.SettlementOf(clock.Now).End, TimeSpan.Zero).AddSeconds(-30);
        await service.GiveAsync(late, 99);
        Sent(late).Should().BeEmpty("they would end at once");
    }

    [Test]
    public void January_rewards_december() => DonationRewardService.SettlementOf(new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero))
        .Period.Should().Be(202612);
}
