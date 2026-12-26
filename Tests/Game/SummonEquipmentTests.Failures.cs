using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;

namespace Tests.Game;

/// <summary>A summon's equipment refused, displaced, or met by a database that fails.</summary>
public partial class SummonEquipmentTests
{
    private static ItemEntity Armor(long id) =>
        new() { Id = id, ItemResourceId = SummonArmor, Flag = (ItemFlag)CardFlag, WearInfo = ItemWearType.None };

    private static Task PutOn(Harness h, uint item) =>
        h.Service.EquipItemAsync(h.Client, new GameActionPackets.PutonItemRequest(24, item, h.Card.SummonHandle));

    [Test]
    public async Task The_dead_the_unknown_item_and_the_failing_database_are_answered()
    {
        var h = new Harness();
        await PutOn(h, 99);
        h.LastResult.Should().Be((ushort)ResultCode.NotExist);

        h.Bag[70] = Armor(70);
        var info = StorageTestHarness.Session(h.Client);
        info.CharacterHp = 0;
        await PutOn(h, 70);
        h.LastResult.Should().Be((ushort)ResultCode.NotActable, "a dead master dresses nobody");
        info.CharacterHp = 10;

        A.CallTo(() => h.Characters.EquipSummonItemAsync(A<string>._, A<uint>._, A<long>._,
            A<Func<ItemEntity, IReadOnlyList<ItemEntity>, int?>>._)).Throws(new InvalidOperationException("base"));
        await PutOn(h, 70);
        h.LastResult.Should().Be((ushort)ResultCode.DBError);

        A.CallTo(() => h.Characters.EquipSummonItemAsync(A<string>._, A<uint>._, A<long>._,
            A<Func<ItemEntity, IReadOnlyList<ItemEntity>, int?>>._)).Returns(new SummonEquipResult(ResultCode.NotActable, null, null));
        await PutOn(h, 70);
        h.LastResult.Should().Be((ushort)ResultCode.NotActable, "no slot for it");

        A.CallTo(() => h.Characters.GetItemByHandleAsync(A<string>._, A<uint>._)).Throws(new InvalidOperationException("base"));
        await PutOn(h, 70);
        h.LastResult.Should().Be((ushort)ResultCode.DBError);

        A.CallTo(() => h.Characters.UnequipSummonItemAsync(A<string>._, A<long>._, A<int>._)).Throws(new InvalidOperationException("base"));
        h.Card.Equipment.Add(new SummonWornItem(70, (int)SummonArmor, 0, 0));
        await h.Service.UnequipItemAsync(h.Client, new GameActionPackets.PutoffItemRequest(0, h.Card.SummonHandle));
        h.LastResult.Should().Be((ushort)ResultCode.DBError);
        await h.Service.UnequipItemAsync(h.Client, new GameActionPackets.PutoffItemRequest(0, 0x12345678));
        h.LastResult.Should().Be((ushort)ResultCode.AccessDenied);
        h.Card.Equipment.Should().ContainSingle("nothing was taken off");
        h.Frames(GamePackets.TM_SC_ITEM_WEAR_INFO).Should().BeEmpty();
    }

    [Test]
    public async Task A_displaced_item_leaves_the_summon_before_the_new_one_shows()
    {
        var h = new Harness();
        h.Bag[70] = Armor(70);
        h.Card.Equipment.Add(new SummonWornItem(69, (int)SummonArmor, 0, 0));
        var worn = Armor(70);
        worn.WearInfo = 0;
        worn.EquippedBySummonId = 9;
        A.CallTo(() => h.Characters.EquipSummonItemAsync(A<string>._, A<uint>._, A<long>._,
            A<Func<ItemEntity, IReadOnlyList<ItemEntity>, int?>>._)).Returns(new SummonEquipResult(ResultCode.Success, worn, Armor(69)));

        await PutOn(h, 70);

        h.Card.Equipment.Select(item => item.ItemId).Should().Equal(70);
        h.Frames(GamePackets.TM_SC_ITEM_WEAR_INFO).Select(frame => BitConverter.ToUInt32(frame, 7)).Should().Equal(69u, 70u);
    }
}
