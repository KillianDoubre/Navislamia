using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Deathmatch;
using Navislamia.Game.Services.Huntaholic;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Riding;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>What keeps an item from being used, and what becomes of it when a use fails half way.</summary>
[TestFixture]
public class ItemUseRefusalTests
{
    private const int Code = 5000, State = 90;

    private sealed class Scene
    {
        public readonly ICharacterService Characters = A.Fake<ICharacterService>();
        public readonly ISkillCastService Casts = A.Fake<ISkillCastService>();
        public readonly IPetSummonService Pets = A.Fake<IPetSummonService>();
        public readonly IStateCatalog States = A.Fake<IStateCatalog>();
        public readonly IEquipmentService Equipment = A.Fake<IEquipmentService>();
        public readonly IPkFieldService Places = A.Fake<IPkFieldService>();
        public readonly IHuntaholicCatalog Huntaholic = A.Fake<IHuntaholicCatalog>();
        public readonly IDeathmatchCatalog Deathmatch = A.Fake<IDeathmatchCatalog>();
        public readonly IItemWearCatalog Wear = A.Fake<IItemWearCatalog>();
        public readonly IStatService Stats = A.Fake<IStatService>();
        public readonly IItemEffectService Effects = A.Fake<IItemEffectService>();
        public readonly StorageTestHarness.FrameConnection Wire = new(Array.Empty<byte>());
        public readonly ItemEntity Item = new() { WearInfo = ItemWearType.None, Id = 200, ItemResourceId = Code, Amount = 2 };
        public readonly GameClient Client;
        private readonly ItemUseService _service;

        public Scene(ItemUseFields? fields = null, params ItemUseFlag[] flags)
        {
            Client = StorageTestHarness.NewGameClient(Wire);
            (Info.CharacterHandle, Info.CharacterName, Info.CharacterLevel, Info.CharacterHp) = (1, "Tester", 50, 100);
            A.CallTo(() => Characters.GetItemByHandleAsync("Tester", 200)).ReturnsLazily(() => Task.FromResult(Item));
            A.CallTo(() => Characters.ConsumeItemAsync("Tester", 200, 1)).Returns(Task.FromResult<long?>(1));
            A.CallTo(() => Pets.TryUseCageAsync(Client, A<long>._, A<uint>._)).Returns(Task.FromResult(false));
            A.CallTo(() => Effects.PlanAsync(A<GameClient>._, A<ItemUseFields>._, A<uint>._, A<string>._))
                .Returns(Task.FromResult(ItemEffectPlan.Nothing));
            A.CallTo(() => Casts.CheckItemSkillTarget(A<GameClient>._, A<int>._, A<uint>._)).Returns(ResultCode.Success);
            A.CallTo(() => Stats.Compute(A<ConnectionInfo>._)).Returns(new CharacterStatResult(new StatBlock { MaxHp = 100 }, new StatBlock()));
            var repository = A.Fake<IItemResourceRepository>();
            A.CallTo(() => repository.GetUseFields()).Returns(new[] { fields ?? Supply });
            A.CallTo(() => repository.GetUseFlags()).Returns(new[] { (Code, flags.Sum(f => 1 << (int)f)) });
            _service = new ItemUseService(Characters, new ItemUseCatalog(repository), Pets, Casts, Stats,
                huntaholics: Huntaholic, stateCatalog: States, equipment: Equipment, pkFields: Places, deathmatch: Deathmatch,
                wear: Wear, effects: Effects);
        }

        public static ItemUseFields Supply => new(Code, 0, 0, ItemBaseType.Supply,
            OptTypes: new[] { (short)ItemEffectInstant.IncHp }, OptVar1: new[] { 10m }, OptVar2: new[] { 0m });
        public ConnectionInfo Info => StorageTestHarness.Session(Client);

        public async Task<ResultCode?> UseAsync(uint target = 0)
        {
            Wire.Sent.Clear();
            await _service.UseAsync(Client, new GameActionPackets.UseItemRequest(200, target, string.Empty));
            var answer = Wire.Sent.Where(f => BitConverter.ToUInt16(f, 4) == 0 && BitConverter.ToUInt16(f, 7) == 253).ToArray();
            return answer.Length == 0 ? null : (ResultCode)BitConverter.ToUInt16(answer.Single(), 9);
        }

        public void MustHaveKeptTheItem() =>
            A.CallTo(() => Characters.ConsumeItemAsync(A<string>._, A<uint>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task An_item_that_is_elsewhere_than_in_the_bag_is_not_used()
    {
        var scene = new Scene();
        foreach (var away in new Action<ItemEntity>[]
                 {
                     i => i.WearInfo = ItemWearType.Weapon, i => i.EquippedBySummonId = 3, i => i.StorageId = 4, i => i.AuctionId = 5
                 })
        {
            (scene.Item.WearInfo, scene.Item.EquippedBySummonId, scene.Item.StorageId, scene.Item.AuctionId) = (ItemWearType.None, null, null, null);
            away(scene.Item);
            (await scene.UseAsync()).Should().BeNull("the official drops it without a word");
        }

        scene.MustHaveKeptTheItem();
    }

    [Test]
    public async Task A_sword_or_a_card_is_not_something_one_uses()
    {
        var scene = new Scene(new ItemUseFields(Code, 0, 0, ItemBaseType.Armor));
        (await scene.UseAsync()).Should().Be(ResultCode.AccessDenied);
        scene.MustHaveKeptTheItem();
    }

    [TestCase(51, 0, ResultCode.LimitMin)]
    [TestCase(0, 49, ResultCode.LimitMax)]
    public async Task The_level_is_judged_by_the_server(int min, int max, ResultCode expected)
    {
        var scene = new Scene(new ItemUseFields(Code, min, max, ItemBaseType.Supply));
        (await scene.UseAsync()).Should().Be(expected);
        scene.MustHaveKeptTheItem();
    }

    [Test]
    public async Task Each_place_forbids_the_items_it_forbids()
    {
        var hunt = new Scene(null, ItemUseFlag.CantUseInHuntaholic);
        (await hunt.UseAsync()).Should().Be(ResultCode.Success);
        A.CallTo(() => hunt.Huntaholic.GetHuntaholicId(A<float>._, A<float>._)).Returns(1);
        (await hunt.UseAsync()).Should().Be(ResultCode.NotActableInHuntaholic);

        (await new Scene(null, ItemUseFlag.UsableInOnlyHuntaholic).UseAsync()).Should().Be(ResultCode.ActableOnlyInHuntaholic);
        (await new Scene(null, ItemUseFlag.UsableInOnlyDeathmatch).UseAsync()).Should().Be(ResultCode.ActableOnlyInDeathMatch);

        var arena = new Scene(null, ItemUseFlag.CantUseInDeathmatch);
        A.CallTo(() => arena.Deathmatch.IsInDeathmatch(A<float>._, A<float>._)).Returns(true);
        (await arena.UseAsync()).Should().Be(ResultCode.NotActableInDeathmatch);

        var fair = new Scene(null, ItemUseFlag.CantUseInEventmap);
        A.CallTo(() => fair.Places.LocationType(A<ConnectionInfo>._)).Returns((short)7);
        (await fair.UseAsync()).Should().Be(ResultCode.NotActableInEventMap);

        var secret = new Scene(null, ItemUseFlag.CantUseInSecretDungeon);
        A.CallTo(() => secret.Places.LocationType(A<ConnectionInfo>._)).Returns((short)12);
        (await secret.UseAsync()).Should().Be(ResultCode.NotActableInSecretDungeon);

        var secroute = new Scene(null, ItemUseFlag.CantUseInSecroute);
        secroute.Info.LocationId = 130107;
        (await secroute.UseAsync()).Should().Be(ResultCode.NotActableInSecroute);
        secroute.MustHaveKeptTheItem();
    }

    [Test]
    public async Task A_rider_a_sitting_player_or_the_wrong_job_depth_is_refused()
    {
        var rider = new Scene(null, ItemUseFlag.CantUseRiding);
        rider.Info.RideHandle = 9;
        (await rider.UseAsync()).Should().Be(ResultCode.LimitRiding);

        var sitting = new Scene(null, ItemUseFlag.CantUseSit);
        sitting.Info.IsSitting = true;
        (await sitting.UseAsync()).Should().Be(ResultCode.NotActable);

        var novice = new Scene();
        var limits = default(ItemWearFields) with { JobDepth = 1 << 2 };
        A.CallTo(() => novice.Wear.TryGetWearFields(A<long>._, out limits)).Returns(true).AssignsOutAndRefParameters(limits);
        (await novice.UseAsync()).Should().Be(ResultCode.LimitJob);
        novice.MustHaveKeptTheItem();
    }

    [Test]
    public async Task The_dead_the_stunned_and_a_pet_scroll_without_a_pet_use_nothing()
    {
        var dead = new Scene();
        dead.Info.CharacterHp = 0;
        (await dead.UseAsync()).Should().Be(ResultCode.NotActable);

        var stunned = new Scene();
        A.CallTo(() => stunned.Casts.Blocks(A<ConnectionInfo>._, Navislamia.Game.Services.Combat.ActionBlock.Item)).Returns(true);
        (await stunned.UseAsync()).Should().Be(ResultCode.NotActable);

        var scroll = new Scene(Scene.Supply with { RenamesPet = true });
        (await scroll.UseAsync()).Should().Be(ResultCode.NotActable);
        scroll.MustHaveKeptTheItem();
        A.CallTo(() => scroll.Pets.HasPetOut(scroll.Client)).Returns(true);
        (await scroll.UseAsync()).Should().Be(ResultCode.Success);
        A.CallTo(() => scroll.Pets.OfferRename(scroll.Client)).MustHaveHappenedOnceExactly();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_use_the_database_cannot_pay_for_gives_nothing(bool fails)
    {
        // A purse of gold: credited only once the unit is gone from the bag.
        var scene = new Scene(Scene.Supply with
        {
            OptTypes = new[] { (short)ItemEffectInstant.GenerateItem }, OptVar1 = new[] { 0m }, OptVar2 = new[] { 700m }
        });
        var consume = A.CallTo(() => scene.Characters.DealAsync("Tester", A<ItemDeal>._));
        if (fails) consume.Throws(new InvalidOperationException("the database is away"));
        else consume.Returns(ItemDealResult.Refused);

        (await scene.UseAsync()).Should().Be(fails ? ResultCode.DBError : ResultCode.NotExist);

        scene.Info.CharacterGold.Should().Be(0);
        scene.Info.TryExpectGold(GoldRules.MaxCarried, GoldRules.MaxCarried).Should().BeTrue("nothing stays expected");
        A.CallTo(() => scene.Casts.AbortItemCast(scene.Client, 200)).MustHaveHappenedOnceExactly();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task An_effect_that_cannot_be_saved_gives_the_item_back(bool throws)
    {
        var scene = new Scene();
        A.CallTo(() => scene.Effects.PlanAsync(A<GameClient>._, A<ItemUseFields>._, A<uint>._, A<string>._)).Returns(Task.FromResult(
            new ItemEffectPlan(ResultCode.Success, throws ? () => throw new InvalidOperationException() : () => Task.FromResult(false), Gold: 50)));

        (await scene.UseAsync()).Should().Be(ResultCode.Unknown);

        A.CallTo(() => scene.Characters.AddCopyAsync("Tester", A<ItemEntity>.That.Matches(item => item.ItemResourceId == Code), 1)).MustHaveHappenedOnceExactly();
        scene.Info.CharacterGold.Should().Be(0);
    }

    [Test]
    public async Task A_refused_effect_or_an_unreadable_bag_spends_nothing()
    {
        var scene = new Scene();
        A.CallTo(() => scene.Effects.PlanAsync(A<GameClient>._, A<ItemUseFields>._, A<uint>._, A<string>._))
            .Returns(Task.FromResult(ItemEffectPlan.Refused(ResultCode.NotActable)));
        (await scene.UseAsync()).Should().Be(ResultCode.NotActable);

        A.CallTo(() => scene.Characters.GetItemByHandleAsync("Tester", 200)).Throws(new InvalidOperationException());
        (await scene.UseAsync()).Should().Be(ResultCode.DBError);
        A.CallTo(() => scene.Characters.GetItemByHandleAsync("Tester", 200)).Returns(Task.FromResult<ItemEntity>(null));
        (await scene.UseAsync()).Should().Be(ResultCode.NotExist);
        scene.MustHaveKeptTheItem();
    }

    private static Scene Mount()
    {
        var scene = new Scene(new ItemUseFields(Code, 0, 0, ItemBaseType.Use, StateId: State, StateLevel: 1,
            OptTypes: new[] { (short)ItemEffectInstant.ToggleState }, OptVar1: new[] { 0m }, OptVar2: new[] { 0m }));
        var riding = default(RidingStateValues);
        A.CallTo(() => scene.States.TryGetRiding(State, out riding)).Returns(true).AssignsOutAndRefParameters(riding);
        A.CallTo(() => scene.Equipment.EquipRideItemAsync(scene.Client, 200)).Returns(Task.FromResult(true));
        A.CallTo(() => scene.Casts.ApplyPermanentState(scene.Client, State, A<int>._)).Returns(true);
        return scene;
    }

    [Test]
    public async Task A_ride_item_is_worn_ridden_and_put_away_by_a_second_use()
    {
        var scene = Mount();
        (await scene.UseAsync()).Should().Be(ResultCode.Success);
        scene.Info.ItemRide.Should().NotBeNull();
        scene.MustHaveKeptTheItem();

        scene.Item.WearInfo = ItemWearType.RideItem;
        scene.Info.ActiveBuffs.Add(new Navislamia.Game.Services.Buffs.ActiveBuff(1, State, 0, 1, 0, uint.MaxValue));
        (await scene.UseAsync()).Should().Be(ResultCode.Success);
        A.CallTo(() => scene.Casts.RemoveState(scene.Client, State)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task A_ride_item_is_refused_to_a_rider_or_when_it_cannot_be_worn_or_its_state_does_not_take()
    {
        var rider = Mount();
        rider.Info.RideHandle = 9;
        (await rider.UseAsync()).Should().Be(ResultCode.AccessDenied);

        var unworn = Mount();
        A.CallTo(() => unworn.Equipment.EquipRideItemAsync(unworn.Client, 200)).Returns(Task.FromResult(false));
        (await unworn.UseAsync()).Should().Be(ResultCode.AccessDenied);

        var refused = Mount();
        A.CallTo(() => refused.Casts.ApplyPermanentState(refused.Client, State, A<int>._)).Returns(false);
        (await refused.UseAsync()).Should().Be(ResultCode.AccessDenied);
        refused.Info.ItemRide.Should().BeNull();
    }
}
