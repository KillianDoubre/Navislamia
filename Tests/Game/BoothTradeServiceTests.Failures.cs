using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Weight;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>A booth trade that stops half way leaves both purses, both bags and the booth as they were.</summary>
public partial class BoothTradeServiceTests
{
    private async Task<ResultCode> BuyTwoAsync()
    {
        Sent(_customer).Clear();
        await _service.HandleBuyAsync(_customer, BoothTradePacketsTests.BuildBuy(OwnerHandle, (OfferedHandle, 240100, 2)));
        var (request, result) = ResultOf(Sent(_customer).Last(frame => Id(frame) == 0));
        request.Should().Be(705);
        return result;
    }

    private void OpenAndWatch(int count = 3, long price = 100)
    {
        Info(_owner).OpenBooth(SellBooth(count, price));
        Info(_customer).BeginWatchingBooth(OwnerHandle);
    }

    private void NothingMoved(long ownerGold = 1000)
    {
        (Info(_owner).CharacterGold, Info(_customer).CharacterGold).Should().Be((ownerGold, 1000L));
        Info(_owner).Booth.Items[0].Count.Should().Be(3, "the units are on offer again");
        Info(_customer).BoothTradeInProgress.Should().Be(0);
    }

    [TestCase(ItemTransferOutcome.NotEnough, ResultCode.NotEnoughItem)]
    [TestCase(ItemTransferOutcome.Worn, ResultCode.NotActable)]
    public async Task Each_refusal_of_the_bag_is_named_and_undone(ItemTransferOutcome outcome, ResultCode expected)
    {
        OpenAndWatch();
        OwnerItem(5);
        A.CallTo(() => _characters.TransferItemsAsync(A<ItemTransfer>._)).Returns(ItemTransferResult.Failed(outcome));
        (await BuyTwoAsync()).Should().Be(expected);
        NothingMoved();
    }

    [Test]
    public async Task A_failing_database_undoes_the_trade_at_every_step()
    {
        OpenAndWatch();
        A.CallTo(() => _characters.GetItemByHandleAsync("Owner", OfferedHandle)).Throws(new InvalidOperationException());
        (await BuyTwoAsync()).Should().Be(ResultCode.DBError);
        NothingMoved();

        OwnerItem(5);
        A.CallTo(() => _characters.TransferItemsAsync(A<ItemTransfer>._)).Throws(new InvalidOperationException());
        (await BuyTwoAsync()).Should().Be(ResultCode.DBError);
        NothingMoved();

        // Read once to judge the item, then failing while its weight is looked up: the units were already set aside.
        var weights = A.Fake<ICarriedWeightService>();
        A.CallTo(() => weights.WeightOf(A<int>._, A<long>._)).Throws(new InvalidOperationException());
        _service = new BoothTradeService(_characters, _visibility, new BoothWatchService(_characters), weights: weights);
        (await BuyTwoAsync()).Should().Be(ResultCode.DBError);
        NothingMoved();
    }

    [Test]
    public async Task Too_heavy_a_purchase_or_too_full_a_purse_stops_the_trade()
    {
        OpenAndWatch();
        OwnerItem(5);
        var weights = A.Fake<ICarriedWeightService>();
        _service = new BoothTradeService(_characters, _visibility, new BoothWatchService(_characters), weights: weights);
        (await BuyTwoAsync()).Should().Be(ResultCode.TooHeavy);
        NothingMoved();

        A.CallTo(() => weights.CanCarry(A<Navislamia.Game.Network.Clients.ConnectionInfo>._, A<float>._)).Returns(true);
        Info(_owner).CharacterGold = BoothTradeRules.MaxGold - 199;
        (await BuyTwoAsync()).Should().Be(ResultCode.TooMuchMoney);
        NothingMoved(BoothTradeRules.MaxGold - 199);
        A.CallTo(() => _characters.TransferItemsAsync(A<ItemTransfer>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task Nothing_is_sold_by_an_owner_who_is_leaving_nor_from_a_booth_that_closed()
    {
        OpenAndWatch();
        OwnerItem(5);
        await Info(_owner).LeaveAsync();
        (await BuyTwoAsync()).Should().Be(ResultCode.NotExist);
        NothingMoved();

        Info(_owner).CloseBooth();
        (await BuyTwoAsync()).Should().Be(ResultCode.NotExist);
        A.CallTo(() => _characters.TransferItemsAsync(A<ItemTransfer>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task An_item_gone_swapped_or_worn_since_the_window_is_not_sold()
    {
        OpenAndWatch();
        A.CallTo(() => _characters.GetItemByHandleAsync("Owner", OfferedHandle)).Returns(Task.FromResult<ItemEntity>(null));
        (await BuyTwoAsync()).Should().Be(ResultCode.NotExist);
        var item = OwnerItem(5);
        item.ItemResourceId = 240101;
        (await BuyTwoAsync()).Should().Be(ResultCode.NotExist);
        (item.ItemResourceId, item.WearInfo) = (240100, ItemWearType.Weapon);
        (await BuyTwoAsync()).Should().Be(ResultCode.NotActable);
        NothingMoved();
    }

    [Test]
    public async Task A_second_request_while_the_first_waits_is_dropped()
    {
        OpenAndWatch();
        OwnerItem(5);
        Info(_customer).BoothTradeInProgress = 1;
        await _service.HandleBuyAsync(_customer, BoothTradePacketsTests.BuildBuy(OwnerHandle, (OfferedHandle, 240100, 2)));
        await _service.OpenBoothAsync(_customer, SellBooth(1, 5));
        Sent(_customer).Should().BeEmpty();
        Info(_customer).IsBoothOpen.Should().BeFalse();
    }

    [Test]
    public async Task A_booth_that_cannot_be_judged_does_not_open()
    {
        Info(_owner).CharacterHp = 100;
        A.CallTo(() => _characters.GetItemByHandleAsync("Owner", OfferedHandle)).Throws(new InvalidOperationException());
        await _service.OpenBoothAsync(_owner, SellBooth(3, 100));
        ResultOf(Sent(_owner).Single()).Should().Be((700, ResultCode.DBError));
        Info(_owner).IsBoothOpen.Should().BeFalse();
        Info(_owner).BoothTradeInProgress.Should().Be(0);
    }
}
