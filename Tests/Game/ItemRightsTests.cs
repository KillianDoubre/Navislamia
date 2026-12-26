using System;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>What may leave a bag, and how. The client greys the button; only the server can refuse the request.</summary>
[TestFixture]
public class ItemRightsTests
{
    private const int Code = 1000;

    private static ItemRights Rights(params ItemUseFlag[] flags)
    {
        var mask = 0;
        foreach (var flag in flags) mask |= 1 << (int)flag;
        var catalog = A.Fake<IItemUseCatalog>();
        A.CallTo(() => catalog.UseFlags(Code)).Returns(mask);
        return new ItemRights(catalog, null);
    }

    private static ItemEntity Item(Action<ItemEntity> change = null)
    {
        var item = new ItemEntity { Id = 5, ItemResourceId = Code, Amount = 1, WearInfo = ItemWearType.None, Flag = ItemFlag.None };
        change?.Invoke(item);
        return item;
    }

    private static ConnectionInfo Session() =>
        StorageTestHarness.Session(StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>())));

    [Test]
    public void An_ordinary_item_may_leave_in_every_way()
    {
        var (rights, info, item) = (Rights(), Session(), Item());

        rights.IsErasable(info, item).Should().BeTrue();
        rights.IsSellable(info, item).Should().BeTrue();
        rights.IsTradable(info, item).Should().BeTrue();
        rights.IsDroppable(info, item).Should().BeTrue();
        rights.IsDonatable(info, item).Should().BeTrue();
        rights.IsStorable(item).Should().BeTrue();
        rights.IsMixForbidden(item).Should().BeFalse();
    }

    [Test]
    public void Each_flag_closes_its_own_way_out()
    {
        var info = Session();
        Rights(ItemUseFlag.CantSell).IsSellable(info, Item()).Should().BeFalse();
        Rights(ItemUseFlag.CantTrade).IsTradable(info, Item()).Should().BeFalse();
        Rights(ItemUseFlag.CantDrop).IsDroppable(info, Item()).Should().BeFalse();
        Rights(ItemUseFlag.Cashitem).IsDroppable(info, Item()).Should().BeFalse();
        Rights(ItemUseFlag.CantDonate).IsDonatable(info, Item()).Should().BeFalse();
        Rights(ItemUseFlag.CantStorage).IsStorable(Item()).Should().BeFalse();
        Rights(ItemUseFlag.CantEnhance).IsMixForbidden(Item()).Should().BeTrue();

        Rights(ItemUseFlag.CantTrade).IsSellable(info, Item()).Should().BeTrue("a bound item is still sold to a merchant");
    }

    [Test]
    public void What_is_worn_held_stored_or_on_sale_never_leaves()
    {
        var (rights, info) = (Rights(), Session());
        foreach (var item in new[]
                 {
                     Item(i => i.WearInfo = ItemWearType.Weapon), Item(i => i.WearInfo = ItemWearType.SpareWeapon),
                     Item(i => i.EquippedBySummonId = 3), Item(i => i.StorageId = 1), Item(i => i.AuctionId = 1),
                 })
        {
            rights.IsErasable(info, item).Should().BeFalse();
            rights.IsSellable(info, item).Should().BeFalse();
            rights.IsTradable(info, item).Should().BeFalse();
            rights.IsDroppable(info, item).Should().BeFalse();
            rights.IsDonatable(info, item).Should().BeFalse();
        }

        rights.IsErasable(info, null).Should().BeFalse();
    }

    [Test]
    public void A_card_that_is_taming_and_a_failed_craft_do_not_change_hands()
    {
        var (rights, info) = (Rights(), Session());
        var failed = Item(i => i.Flag = (ItemFlag)(1 << (int)ItemFlag.Failed));
        rights.IsTradable(info, failed).Should().BeFalse();
        rights.IsDroppable(info, failed).Should().BeFalse();
        rights.IsSellable(info, failed).Should().BeTrue();

        info.TamingCardItemId = 5;
        rights.IsSellable(info, Item()).Should().BeFalse();
        rights.IsTradable(info, Item()).Should().BeFalse();
        rights.IsErasable(info, Item()).Should().BeTrue();
    }

    [Test]
    public void A_worn_out_item_does_not_change_hands()
    {
        var items = A.Fake<IItemMatchCatalog>();
        ItemMatchFields ignored;
        A.CallTo(() => items.TryGetFields(Code, out ignored)).Returns(true).AssignsOutAndRefParameters(
            new ItemMatchFields(Code, default, default, 1, default) { Mix = ItemMixFields.Empty with { MaxEtherealDurability = 10 } });
        var rights = new ItemRights(null, items);

        rights.IsTradable(Session(), Item()).Should().BeFalse();
        rights.IsTradable(Session(), Item(i => i.EtherealDurability = 1)).Should().BeTrue();
    }

    [Test]
    public void The_same_make_is_judged_on_everything_a_buyer_sees()
    {
        var shown = Item(i => { i.Enhance = 10; i.SocketItemIds = new long[] { 7, 0, 0, 0 }; });
        ItemEntity Offered(Action<ItemEntity> change = null)
        {
            var item = Item(i => { i.Id = 6; i.Enhance = 10; i.SocketItemIds = new long[] { 7 }; });
            change?.Invoke(item);
            return item;
        }

        ItemRights.IsSameMake(shown, Offered()).Should().BeTrue("missing sockets are empty ones");
        ItemRights.IsSameMake(shown, Offered(i => i.Enhance = 0)).Should().BeFalse("a +0 is not sold as a +10");
        ItemRights.IsSameMake(shown, Offered(i => i.Level = 2)).Should().BeFalse();
        ItemRights.IsSameMake(shown, Offered(i => i.Endurance = 1)).Should().BeFalse();
        ItemRights.IsSameMake(shown, Offered(i => i.SocketItemIds = null)).Should().BeFalse();
        ItemRights.IsSameMake(shown, Offered(i => i.ItemResourceId = 1)).Should().BeFalse();
    }
}
