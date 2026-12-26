using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Trade;

namespace Tests.Game;

/// <summary>The trade that ends without an exchange, and the offers that change before it does.</summary>
public partial class PlayerTradeTests
{
    [Test]
    public async Task Nothing_asked_while_the_exchange_is_written_reopens_the_bags()
    {
        await Open();
        await Send(_ana, 2, TradeMode.AddGold, count: 10);
        var saved = new TaskCompletionSource<ItemExchangeResult>();
        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).Returns(saved.Task);
        await Send(_ana, 2, TradeMode.Freeze);
        await Send(_bo, 1, TradeMode.Freeze);
        await Send(_ana, 2, TradeMode.Confirm);
        var exchange = Send(_bo, 1, TradeMode.Confirm);
        Clear();

        await Send(_ana, 2, TradeMode.Cancel);
        await Send(_ana, 1, TradeMode.Cancel);
        await Send(_bo, 1, TradeMode.Request);

        exchange.IsCompleted.Should().BeFalse();
        (Info(_ana).IsTrading, Info(_bo).IsTrading).Should().Be((true, true));
        Trades(_ana).Concat(Trades(_bo)).Should().BeEmpty();

        saved.SetResult(null);
        await exchange;
        (Info(_ana).IsTrading, Info(_bo).IsTrading).Should().Be((false, false));
    }

    private async Task FreezeAndConfirmAsync()
    {
        await Send(_ana, 2, TradeMode.Freeze);
        await Send(_bo, 1, TradeMode.Freeze);
        await Send(_ana, 2, TradeMode.Confirm);
        await Send(_bo, 1, TradeMode.Confirm);
    }

    private void NothingMoved(long ana = 1000, long bo = 1000)
    {
        (Info(_ana).CharacterGold, Info(_bo).CharacterGold).Should().Be((ana, bo));
        (Info(_ana).IsTrading, Info(_bo).IsTrading).Should().Be((false, false));
        Trades(_ana).Concat(Trades(_bo)).Should().NotContain(t => t.Mode == TradeMode.Process);
    }

    [Test]
    public async Task AnItemTakenBackIsNotGiven()
    {
        await Open();
        Item(_ana, 10, amount: 5);
        await Send(_ana, 2, TradeMode.RemoveItem, uid: 10, count: 5);
        Results(_ana).Should().Equal(ResultCode.NotExist);

        await Send(_ana, 2, TradeMode.AddItem, uid: 10, count: 5);
        await Send(_ana, 2, TradeMode.RemoveItem, uid: 10, count: 5);
        Trades(_bo).Last().Mode.Should().Be(TradeMode.RemoveItem);

        ItemExchange exchange = null;
        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).Invokes((ItemExchange e) => exchange = e)
            .Returns(ItemExchangeResult.Failed(ItemTransferOutcome.ItemMissing));
        await FreezeAndConfirmAsync();
        exchange.FirstGives.Concat(exchange.SecondGives).Should().BeEmpty();
    }

    [Test]
    public async Task NothingChangesOnceTheWindowIsFrozen()
    {
        await Open();
        Item(_ana, 10, amount: 5);
        await Send(_ana, 2, TradeMode.AddItem, uid: 10, count: 2);
        await Send(_ana, 2, TradeMode.Freeze);
        Clear();

        await Send(_ana, 2, TradeMode.ModifyCount, uid: 10, count: 5);
        await Send(_ana, 2, TradeMode.RemoveItem, uid: 10, count: 2);
        await Send(_ana, 2, TradeMode.AddGold, count: 10);

        Trades(_bo).Should().NotContain(t => t.Mode == TradeMode.ModifyCount || t.Mode == TradeMode.RemoveItem || t.Mode == TradeMode.AddGold);
    }

    [Test]
    public async Task APurseTheOtherWouldOverflowEndsTheTradeForBoth()
    {
        Info(_bo).CharacterGold = BoothTradeRules.MaxGold - 100;
        await Open();
        await Send(_ana, 2, TradeMode.AddGold, count: 250);
        await FreezeAndConfirmAsync();

        Results(_ana).Should().Equal(ResultCode.TooMuchMoney);
        Results(_bo).Should().Equal(ResultCode.TooMuchMoney);
        NothingMoved(bo: BoothTradeRules.MaxGold - 100);
        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task GoldSpentSinceTheOfferGivesNothing()
    {
        foreach (var (spender, other) in new[] { (_ana, _bo), (_bo, _ana) })
        {
            (Info(_ana).CharacterGold, Info(_bo).CharacterGold) = (1000, 1000);
            await Open();
            await Send(_ana, 2, TradeMode.AddGold, count: 900);
            await Send(_bo, 1, TradeMode.AddGold, count: 800);
            Info(spender).TryDebitGold(700).Should().BeTrue();
            await FreezeAndConfirmAsync();

            Info(spender).CharacterGold.Should().Be(300);
            Info(other).CharacterGold.Should().Be(1000);
            Results(_ana).Should().Equal(ResultCode.AccessDenied);
        }

        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task APlaceUnderTheCapTakenMeanwhileGivesTheGoldBack()
    {
        // The balance alone fits, the gold another operation is about to bring does not.
        foreach (var crowded in new[] { _ana, _bo })
        {
            (Info(_ana).CharacterGold, Info(_bo).CharacterGold) = (1000, 1000);
            Info(crowded).TryExpectGold(BoothTradeRules.MaxGold - 1000, BoothTradeRules.MaxGold).Should().BeTrue();
            await Open();
            await Send(crowded == _ana ? _bo : _ana, crowded == _ana ? 1u : 2u, TradeMode.AddGold, count: 250);
            await FreezeAndConfirmAsync();

            NothingMoved();
            Results(_bo).Should().Equal(ResultCode.AccessDenied);
            Info(crowded).ForgetExpectedGold(BoothTradeRules.MaxGold - 1000);
        }

        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task AFailingDatabaseOrAPlayerLeavingUndoesTheTrade()
    {
        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).Throws(new InvalidOperationException());
        await Open();
        await Send(_ana, 2, TradeMode.AddGold, count: 250);
        await FreezeAndConfirmAsync();
        NothingMoved();

        await Info(_bo).LeaveAsync();
        await Open();
        await Send(_ana, 2, TradeMode.AddGold, count: 250);
        await FreezeAndConfirmAsync();
        NothingMoved();
        A.CallTo(() => _characters.ExchangeItemsAsync(A<ItemExchange>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task AnItemThatCannotBeReadIsNotOffered()
    {
        await Open();
        A.CallTo(() => _characters.GetItemByHandleAsync("Ana", 10)).Throws(new InvalidOperationException());
        await Send(_ana, 2, TradeMode.AddItem, uid: 10, count: 1);
        await Send(_ana, 2, TradeMode.AddItem, uid: long.MaxValue, count: 1);
        Results(_ana).Should().Equal(ResultCode.NotExist, ResultCode.NotExist);
        Trades(_bo).Should().BeEmpty();
    }

    [Test]
    public async Task NamingOneselfEndsTheOpenTradeAndAWindowWithoutACharacterDoesNothing()
    {
        await Open();
        await Send(_ana, 1, TradeMode.AddGold, count: 1);
        Trades(_bo).Should().Contain(t => t.Mode == TradeMode.Cancel);
        Info(_bo).IsTrading.Should().BeFalse();

        Clear();
        Info(_ana).CharacterHandle = 0;
        await Send(_ana, 2, TradeMode.Request);
        Sent(_ana).Concat(Sent(_bo)).Should().BeEmpty();
    }
}
