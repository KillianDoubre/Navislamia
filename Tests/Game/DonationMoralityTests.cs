using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;

namespace Tests.Game;

/// <summary>The altar: gifts become moral points (onDonateItem) and moral points buy rewards (onDonateReward).</summary>
[TestFixture]
public class DonationMoralityTests
{
    [Test]
    public void Ten_thousand_gold_is_worth_one_moral_point()
    {
        ItemDonateService.MoralPoints(10_000).Should().Be(1m);
        ItemDonateService.MoralPoints(12_345).Should().Be(1.2345m);
        ItemDonateService.MoralPoints(1).Should().Be(0.0001m);
        ItemDonateService.MoralPoints(-5).Should().Be(0m);
    }

    [Test]
    public async Task Moral_points_buy_the_official_rewards_or_the_selection_is_refused()
    {
        var characters = A.Fake<ICharacterService>();
        var given = ItemDealResult.Refused with { Done = true, Given = new[] { new ItemEntity { WearInfo = ItemWearType.None, Id = 90, ItemResourceId = 3620026, Amount = 1 } } };
        A.CallTo(() => characters.DealAsync("Ana", A<ItemDeal>._)).Returns(given);
        var service = new ItemDonateService(characters, null, null);
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterName = "Ana";
        info.CharacterHandle = 7;
        info.ImmoralPoint = -6000m;

        (await service.RewardAsync(client, new[] { new GameActionPackets.DonateRewardEntry(3, 1) }))
            .Should().Be(ResultCode.NotOwn, "30 000 points are not covered by 6 000");

        (await service.RewardAsync(client, new[]
            {
                new GameActionPackets.DonateRewardEntry(0, 1), new GameActionPackets.DonateRewardEntry(1, 1)
            })).Should().Be(ResultCode.Success);
        info.ImmoralPoint.Should().Be(0m, "1 000 + 5 000 points spent");
        A.CallTo(() => characters.DealAsync("Ana", A<ItemDeal>.That.Matches(deal => deal.Given.SequenceEqual(
            new[] { new ItemGrant(3620026, 1, null), new ItemGrant(3620025, 1, null) })
            && deal.Purse().ImmoralPoint == 0m))).MustHaveHappenedOnceExactly();

        A.CallTo(() => characters.DealAsync("Ana", A<ItemDeal>._)).Throws(new InvalidOperationException("no database"));
        info.ImmoralPoint = -1000m;
        (await service.RewardAsync(client, new[] { new GameActionPackets.DonateRewardEntry(0, 1) })).Should().Be(ResultCode.DBError);
        info.ImmoralPoint.Should().Be(-1000m, "nothing was given, nothing is paid");

        (await service.RewardAsync(client, new[] { new GameActionPackets.DonateRewardEntry(9, 1) }))
            .Should().Be(ResultCode.InvalidArgument);
    }
}
