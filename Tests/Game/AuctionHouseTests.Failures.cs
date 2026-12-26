using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Weight;

namespace Tests.Game;

/// <summary>What the auction house refuses, and the gold it gives back when the database does not follow.</summary>
public partial class AuctionHouseTests
{
    private static ConnectionInfo Session(GameClient client) => StorageTestHarness.Session(client);
    private static ResultCode Last(GameClient client) => (ResultCode)LastResult(client).Result;

    [Test]
    public async Task A_database_that_is_away_costs_nobody_anything()
    {
        var seller = Player(1, "Ana", 1_000);
        var bo = Player(2, "Bo", 50_000);
        var auction = (int)await Sell(seller, 10_000, 20_000);
        var taxed = Session(seller).CharacterGold;
        var pile = _store.Give(1, Sword, 1);
        _store.Away = true;

        await _service.RegisterAsync(seller, (uint)pile.Id, 1, 10_000, 0, 1);
        Last(seller).Should().Be(ResultCode.DBError);
        Session(seller).CharacterGold.Should().Be(taxed, "the tax comes back");

        await _service.BidAsync(bo, auction, 10_000);
        Last(bo).Should().Be(ResultCode.DBError);
        await _service.InstantPurchaseAsync(bo, auction);
        Last(bo).Should().Be(ResultCode.DBError);
        Session(bo).CharacterGold.Should().Be(50_000);
        await _service.CancelAsync(seller, auction);
        Last(seller).Should().Be(ResultCode.DBError);

        // Nothing was forgotten in memory either: everything goes through once the database answers.
        _store.Away = false;
        await _service.BidAsync(bo, auction, 10_000);
        Last(bo).Should().Be(ResultCode.Success);
        Session(bo).CharacterGold.Should().Be(40_000);
        _store.Bags[1].Should().ContainSingle(i => i.Id == pile.Id);
    }

    [Test]
    public async Task A_withdrawal_that_fails_can_be_made_again()
    {
        var seller = Player(1, "Ana", 1_000);
        var bo = Player(2, "Bo", 50_000);
        await _service.InstantPurchaseAsync(bo, (int)await Sell(seller, 10_000, 20_000));
        var price = KeepingsOf(seller).OrderByDescending(k => k.Gold).First();
        var before = Session(seller).CharacterGold;

        _store.Away = true;
        await _service.TakeAsync(seller, (int)price.Id);
        Last(seller).Should().Be(ResultCode.DBError);
        Session(seller).CharacterGold.Should().Be(before);

        _store.Away = false;
        await _service.TakeAsync(seller, (int)price.Id);
        Session(seller).CharacterGold.Should().Be(before + price.Gold);
        await _service.TakeAsync(seller, (int)price.Id);
        Last(seller).Should().Be(ResultCode.NotExist);
        Session(seller).CharacterGold.Should().Be(before + price.Gold, "once only");
    }

    [Test]
    public async Task Nobody_deals_with_the_auctions_from_a_booth()
    {
        var seller = Player(1, "Ana", 1_000);
        var bo = Player(2, "Bo", 50_000);
        var auction = (int)await Sell(seller, 10_000, 20_000);
        Session(bo).BeginWatchingBooth(1);

        await _service.BidAsync(bo, auction, 10_000);
        Last(bo).Should().Be(ResultCode.NotActableWhileUsingBooth);
        await _service.InstantPurchaseAsync(bo, auction);
        Last(bo).Should().Be(ResultCode.NotActableWhileUsingBooth);
        await _service.TakeAsync(bo, 1);
        Last(bo).Should().Be(ResultCode.NotActableWhileUsingBooth);
        Session(bo).CharacterGold.Should().Be(50_000);
    }

    [Test]
    public async Task Requests_naming_nothing_or_costing_too_much_are_refused()
    {
        var seller = Player(1, "Ana", 1_000);
        var bo = Player(2, "Bo", 9_999);
        var auction = (int)await Sell(seller, 10_000, 20_000);

        await _service.InstantPurchaseAsync(bo, 0); Last(bo).Should().Be(ResultCode.InvalidArgument);
        await _service.TakeAsync(bo, 0); Last(bo).Should().Be(ResultCode.InvalidArgument);
        await _service.BidAsync(bo, auction, -5); Last(bo).Should().Be(ResultCode.InvalidArgument);
        await _service.BidAsync(bo, auction, 10_000); Last(bo).Should().Be(ResultCode.NotEnoughMoney);
        await _service.InstantPurchaseAsync(bo, auction); Last(bo).Should().Be(ResultCode.NotEnoughMoney);
        await _service.InstantPurchaseAsync(bo, 999_999); Last(bo).Should().Be(ResultCode.NotExist);
        Session(bo).CharacterGold.Should().Be(9_999);
    }

    [Test]
    public async Task An_item_too_heavy_stays_in_the_keeping()
    {
        var weights = A.Fake<ICarriedWeightService>();
        var seller = Player(1, "Ana", 1_000);
        await _service.CancelAsync(seller, (int)await Sell(seller, 10_000, 0));
        var entry = KeepingsOf(seller).Single(k => k.ItemId is not null);
        var service = new AuctionService(_store, A.Fake<IAuctionCatalog>(), new SellCatalog(), players: _players, weights: weights,
            utcNow: () => _now, clock: () => _tick, runTicks: false);

        await service.TakeAsync(seller, (int)entry.Id);
        Last(seller).Should().Be(ResultCode.TooHeavy);
        KeepingsOf(seller).Should().Contain(entry);
    }

    [Test]
    public async Task What_nobody_took_in_time_is_gone_with_its_item()
    {
        var seller = Player(1, "Ana", 1_000);
        await _service.CancelAsync(seller, (int)await Sell(seller, 10_000, 0));
        var entry = KeepingsOf(seller).Single(k => k.ItemId is not null);

        _now = entry.ExpireTime.AddSeconds(-1);
        await _service.ProcessAsync();
        KeepingsOf(seller).Should().Contain(entry);

        _store.Away = true;
        _now = entry.ExpireTime;
        await _service.ProcessAsync();
        _store.Away = false;
        KeepingsOf(seller).Should().Contain(entry, "nothing is forgotten before it is written");

        await _service.ProcessAsync();
        KeepingsOf(seller).Should().BeEmpty();
        _store.Items.Should().NotContainKey(entry.ItemId.Value);
        await _service.TakeAsync(seller, (int)entry.Id);
        Last(seller).Should().Be(ResultCode.NotExist);
    }
}
