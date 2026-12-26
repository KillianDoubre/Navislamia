using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Friends;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.ItemShop;
using Navislamia.Game.Services.Jobs;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>
/// The effects of <c>StructCreature::onItemUseEffect</c> on the account, the name, the job, the look and the place: what is
/// refused before the item is spent, what is done once it is, and what gives it back.
/// </summary>
[TestFixture]
public class ItemEffectServiceTests
{
    private const uint Me = 1, Friend = 2;

    private ICharacterService _characters;
    private ISkillCastService _states;
    private IStatService _stats;
    private IStateCatalog _stateCatalog;
    private IWarpService _warp;
    private IPlayerVisibilityService _players;
    private IPkFieldService _places;
    private IJobChangeService _jobs;
    private ICreatureService _creatures;
    private IItemShopService _shop;
    private IFriendService _friends;
    private PlayerRegistry _registry;

    [SetUp]
    public void SetUp()
    {
        _characters = A.Fake<ICharacterService>();
        _states = A.Fake<ISkillCastService>();
        _stats = A.Fake<IStatService>();
        _stateCatalog = A.Fake<IStateCatalog>();
        _warp = A.Fake<IWarpService>();
        _players = A.Fake<IPlayerVisibilityService>();
        _places = A.Fake<IPkFieldService>();
        _jobs = A.Fake<IJobChangeService>();
        _creatures = A.Fake<ICreatureService>();
        _shop = A.Fake<IItemShopService>();
        _friends = A.Fake<IFriendService>();
        _registry = new PlayerRegistry();
        A.CallTo(() => _players.Registry).Returns(_registry);
        A.CallTo(() => _stateCatalog.Exists(A<int>._)).Returns(true);
        A.CallTo(() => _stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 200, MaxMp = 200, MaxStamina = 500_000 }, new StatBlock()));
        A.CallTo(() => _characters.NameReformat(A<string>._)).Returns(null);
    }

    private ItemEffectService Service() => new(_characters, _states, _stats, _stateCatalog, _warp, _players, places: _places,
        jobs: _jobs, creatures: _creatures, shop: _shop, friends: _friends, random: new Random(1));

    private (GameClient Client, ConnectionInfo Info, StorageTestHarness.FrameConnection Connection) Player(uint handle, string name)
    {
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = handle;
        info.CharacterName = name;
        info.CharacterLevel = 60;
        info.CharacterHp = 100;
        StorageTestHarness.StandAt(client, 5000 + handle * 100, 6000);
        _registry.Register(handle, client);
        return (client, info, connection);
    }

    private static ItemUseFields Item(ItemEffectInstant effect, decimal var1 = 0, decimal var2 = 0, int? state = null,
        int level = 0, int seconds = 0, string script = null, int id = 900000) =>
        new(id, 0, 0, ItemBaseType.Supply, OptTypes: new[] { (short)effect, (short)0 }, OptVar1: new[] { var1, 0 },
            OptVar2: new[] { var2, 0 }, StateId: state, StateLevel: level, StateTime: seconds, Script: script);

    private static string[] Lines(StorageTestHarness.FrameConnection connection) => connection.Sent
        .Where(f => BitConverter.ToUInt16(f, 4) == (ushort)GamePackets.TM_SC_CHAT)
        .Select(f => Encoding.Latin1.GetString(f)).ToArray();

    [Test]
    public void Every_consumable_of_the_client_has_an_effect_the_server_carries_out()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "item-use.73.json");
        var items = JsonSerializer.Deserialize<ItemUseFields[]>(File.ReadAllText(path));
        items.Should().HaveCountGreaterThan(1700);

        items.SelectMany(ItemEffects.Slots).Select(slot => slot.Effect).Distinct()
            .Should().OnlyContain(effect => Enum.IsDefined(effect));

        // Test and event items without any effect: they are refused and kept.
        items.Where(item => !ItemEffects.Slots(item).Any() && item.Script is null && !item.RenamesPet).Select(item => item.Id)
            .Should().BeEquivalentTo(new[] { 960061, 960062, 2011529, 2011535, 2011541, 2011547, 2011559, 2000294, 2000295, 2000296 });
    }

    [Test]
    public async Task An_effect_nobody_knows_is_refused()
    {
        var (client, _, _) = Player(Me, "Tester");
        (await Service().PlanAsync(client, Item((ItemEffectInstant)999), 0, null)).Refusal.Should().Be(ResultCode.NotActable);
    }

    [Test]
    public async Task Stamina_is_filled_up_to_its_maximum_and_never_lowered()
    {
        var (client, info, _) = Player(Me, "Tester");
        info.CharacterStamina = 470_000;
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.IncStamina, 50_000), 0, null);
        await plan.After();
        info.CharacterStamina.Should().Be(500_000);

        info.CharacterStamina = 600_000;
        await plan.After();
        info.CharacterStamina.Should().Be(600_000);
    }

    [Test]
    public async Task A_purse_and_a_point_ticket_draw_between_their_bounds()
    {
        var (client, info, _) = Player(Me, "Tester");
        var service = Service();
        for (var i = 0; i < 50; i++)
        {
            (await service.PlanAsync(client, Item(ItemEffectInstant.IncGold, 100, 200), 0, null)).Gold.Should().BeInRange(100, 200);
        }

        await (await service.PlanAsync(client, Item(ItemEffectInstant.IncHuntaholicPoint, 30, 30), 0, null)).After();
        info.HuntaholicPoint.Should().Be(30);
    }

    [Test]
    public async Task A_state_already_running_does_not_spend_a_second_saver()
    {
        var (client, info, _) = Player(Me, "Tester");
        var service = Service();
        async Task<ResultCode> Use(int state) =>
            (await service.PlanAsync(client, Item(ItemEffectInstant.AddState, state: state, level: 1, seconds: 60), 0, null)).Refusal;

        (await Use(4003)).Should().Be(ResultCode.Success);
        info.ActiveBuffs.Add(new ActiveBuff { StateId = 4003 });
        (await Use(4003)).Should().Be(ResultCode.AlreadyStaminaSaved);
        (await Use(4110)).Should().Be(ResultCode.Success);
        info.ActiveBuffs.Add(new ActiveBuff { StateId = 4102 });
        (await Use(4110)).Should().Be(ResultCode.AlreadySuperSaver);
    }

    [Test]
    public async Task A_state_the_server_does_not_have_is_refused()
    {
        var (client, _, _) = Player(Me, "Tester");
        A.CallTo(() => _stateCatalog.Exists(77)).Returns(false);
        (await Service().PlanAsync(client, Item(ItemEffectInstant.AddState, state: 77, level: 1, seconds: 60), 0, null))
            .Refusal.Should().Be(ResultCode.NotActable);
        (await Service().PlanAsync(client, Item(ItemEffectInstant.AddState), 0, null)).Refusal.Should().Be(ResultCode.NotActable);
    }

    [Test]
    public async Task The_second_kind_of_state_item_puts_the_state_of_its_slot()
    {
        var (client, _, _) = Player(Me, "Tester");
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.AddStateEx, 201086, 30, seconds: 300), 0, null);
        await plan.After();
        A.CallTo(() => _states.ApplyState(client, 201086, 30, ServerClock.FromSeconds(300))).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task A_reset_is_judged_first_and_both_effects_are_one_reset()
    {
        var (client, _, _) = Player(Me, "Tester");
        (await Service().PlanAsync(client, Item(ItemEffectInstant.ResetSkill, 1), 0, null)).Refusal.Should().Be(ResultCode.AccessDenied);

        A.CallTo(() => _jobs.CanResetByItem(client, A<ItemReset>._, A<int>._)).Returns(true);
        A.CallTo(() => _jobs.ResetByItemAsync(client, A<ItemReset>._, A<int>._)).Returns(Task.FromResult(true));
        var both = new ItemUseFields(920008, 0, 0, ItemBaseType.Supply, OptTypes: new short[] { 113, 118 },
            OptVar1: new decimal[] { 1, 0 }, OptVar2: new decimal[] { 0, 0 });
        var plan = await Service().PlanAsync(client, both, 0, null);
        A.CallTo(() => _jobs.ResetByItemAsync(client, A<ItemReset>._, A<int>._)).MustNotHaveHappened();
        (await plan.Commit()).Should().BeTrue();
        A.CallTo(() => _jobs.ResetByItemAsync(client, ItemReset.SkillsAndJob, 1)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _jobs.ResetByItemAsync(client, A<ItemReset>._, A<int>._)).MustHaveHappenedOnceExactly();
    }

    [TestCase("")]
    [TestCase("abc")]
    [TestCase("Tester")]
    [TestCase("Bad Name")]
    [TestCase("ThisNameIsFarTooLongToBeOne")]
    public async Task A_name_that_cannot_be_given_keeps_the_item(string name)
    {
        var (client, _, connection) = Player(Me, "Tester");
        (await Service().PlanAsync(client, Item(ItemEffectInstant.RenameCharacter, 1), 0, name)).Refusal.Should().Be(ResultCode.Unknown);
        Lines(connection).Should().ContainSingle().Which.Should().Contain("@NOTICE");
    }

    [Test]
    public async Task A_taken_name_is_refused_before_the_item_is_spent()
    {
        var (client, _, _) = Player(Me, "Tester");
        A.CallTo(() => _characters.CharacterExistsAsync("Taken")).Returns(Task.FromResult(true));
        (await Service().PlanAsync(client, Item(ItemEffectInstant.RenameCharacter, 1), 0, "Taken")).Refusal.Should().Be(ResultCode.Unknown);
    }

    [TestCase(1, false)]
    [TestCase(0, true)]
    public async Task A_rename_ticket_renames_and_one_kind_keeps_the_friend_lists(int var1, bool keepsLists)
    {
        var (client, info, _) = Player(Me, "Tester");
        A.CallTo(() => _characters.RenameCharacterByItemAsync("Tester", "Renamed")).Returns(Task.FromResult(ResultCode.Success));
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.RenameCharacter, var1), 0, "Renamed");
        info.CharacterName.Should().Be("Tester");
        (await plan.Commit()).Should().BeTrue();
        info.CharacterName.Should().Be("Renamed");
        A.CallTo(() => _friends.OnRenamedKeepingLists(client)).MustHaveHappened(keepsLists ? 1 : 0, Times.Exactly);
        A.CallTo(() => _friends.OnRenamedAsync(client)).MustHaveHappened(keepsLists ? 0 : 1, Times.Exactly);
        // The free change of /change_name is not used up.
        A.CallTo(() => _characters.RenameCharacterAsync(A<string>._, A<string>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_name_taken_meanwhile_fails_the_commit()
    {
        var (client, info, _) = Player(Me, "Tester");
        A.CallTo(() => _characters.RenameCharacterByItemAsync("Tester", "Renamed")).Returns(Task.FromResult(ResultCode.AlreadyExist));
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.RenameCharacter, 1), 0, "Renamed");
        (await plan.Commit()).Should().BeFalse();
        info.CharacterName.Should().Be("Tester");
    }

    [Test]
    public async Task A_companion_ticket_goes_to_a_companion_only()
    {
        var (client, info, _) = Player(Me, "Tester");
        var (_, other, _) = Player(Friend, "Buddy");
        var service = Service();
        async Task<ItemEffectPlan> To(string name) => await service.PlanAsync(client, Item(ItemEffectInstant.WarpToPlayer), 0, name);

        (await To("Nobody")).Refusal.Should().Be(ResultCode.AccessDenied);
        (await To("Tester")).Refusal.Should().Be(ResultCode.AccessDenied);
        (await To("Buddy")).Refusal.Should().Be(ResultCode.AccessDenied, "a stranger's place is nobody's business");

        info.PartyId = other.PartyId = 5;
        var plan = await To("buddy");
        plan.Refusal.Should().Be(ResultCode.Success);
        await plan.After();
        A.CallTo(() => _warp.Warp(client, other.X, other.Y, other.Layer)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task A_companion_ticket_stops_at_the_closed_places()
    {
        var (client, info, _) = Player(Me, "Tester");
        var (_, other, _) = Player(Friend, "Buddy");
        info.GuildId = other.GuildId = 9;
        var service = Service();
        async Task<ResultCode> To(int intoSecret = 0) =>
            (await service.PlanAsync(client, Item(ItemEffectInstant.WarpToPlayer, 0, intoSecret), 0, "Buddy")).Refusal;

        A.CallTo(() => _places.LocationType(other)).Returns((short)12);
        (await To()).Should().Be(ResultCode.TargetInSecretDungeon);
        (await To(1)).Should().Be(ResultCode.Success);
        A.CallTo(() => _places.LocationType(other)).Returns((short)7);
        (await To(1)).Should().Be(ResultCode.TargetInEventMap);
        A.CallTo(() => _places.LocationType(other)).Returns((short)0);
        other.LocationId = 130101;
        (await To(1)).Should().Be(ResultCode.TargetInSecroute);
    }

    [Test]
    public async Task The_companion_who_moved_to_a_closed_place_meanwhile_is_not_joined()
    {
        var (client, info, _) = Player(Me, "Tester");
        var (_, other, _) = Player(Friend, "Buddy");
        info.PartyId = other.PartyId = 5;
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.WarpToPlayer), 0, "Buddy");
        A.CallTo(() => _places.LocationType(other)).Returns((short)12);
        await plan.After();
        A.CallTo(_warp).MustNotHaveHappened();
    }

    [Test]
    public async Task A_coupon_credits_what_its_tooltip_says_and_is_kept_when_the_shop_is_closed()
    {
        var (client, info, _) = Player(Me, "Tester");
        info.AccountId = 42;
        (await Service().PlanAsync(client, Item(ItemEffectInstant.AddCash), 0, null)).Refusal.Should().Be(ResultCode.NotActable);

        A.CallTo(() => _shop.Enabled).Returns(true);
        A.CallTo(() => _shop.AddPointsAsync(42, 100)).Returns(Task.FromResult<long?>(350));
        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.AddCash), 0, null);
        (await plan.Commit()).Should().BeTrue();

        A.CallTo(() => _shop.AddPointsAsync(42, 100)).Returns(Task.FromResult<long?>(null));
        (await plan.Commit()).Should().BeFalse("a balance at its ceiling gives the coupon back");
    }

    [Test]
    public async Task A_dye_changes_the_colour_alone_and_the_same_one_is_refused()
    {
        var (client, info, connection) = Player(Me, "Tester");
        info.Appearance = new PlayerAppearance { HairId = 103, HairColorIndex = 2, HairColorRgb = 0, FaceId = 7 };
        A.CallTo(() => _characters.SaveHairAsync("Tester", 103, 5, 0)).Returns(Task.FromResult(true));

        (await Service().PlanAsync(client, Item(ItemEffectInstant.HairDyeing, 2, 0), 0, null)).Refusal.Should().Be(ResultCode.AccessDenied);
        (await Service().PlanAsync(client, Item(ItemEffectInstant.SetHairStyle, 103), 0, null)).Refusal.Should().Be(ResultCode.AccessDenied);

        var plan = await Service().PlanAsync(client, Item(ItemEffectInstant.HairDyeing, 5, 0), 0, null);
        (await plan.Commit()).Should().BeTrue();
        (info.Appearance.HairId, info.Appearance.HairColorIndex, info.Appearance.FaceId).Should().Be((103u, 5u, 7u));
        var frame = connection.Sent.Single(f => BitConverter.ToUInt16(f, 4) == (ushort)GamePackets.TM_SC_HAIR_INFO);
        (BitConverter.ToUInt32(frame, 7), BitConverter.ToUInt32(frame, 11), BitConverter.ToInt32(frame, 15)).Should().Be((Me, 103u, 5));
    }

    [Test]
    public async Task A_blessing_of_the_world_reaches_everyone_once_until_its_delay()
    {
        var (client, _, connection) = Player(Me, "Tester");
        var (other, _, _) = Player(Friend, "Buddy");
        var service = Service();
        var item = Item(ItemEffectInstant.CastWorldState, 1800, state: 9946, level: 1, seconds: 1800);
        var first = await service.PlanAsync(client, item, 0, null);
        var second = await service.PlanAsync(other, item, 0, null);
        (await first.Commit()).Should().BeTrue();
        (await second.Commit()).Should().BeFalse("two blessings used together leave one of them unspent");
        A.CallTo(() => _states.ApplyWorldState(client, 9946, 1, ServerClock.FromSeconds(1800))).MustHaveHappenedOnceExactly();
        A.CallTo(() => _states.ApplyWorldState(other, 9946, 1, ServerClock.FromSeconds(1800))).MustHaveHappenedOnceExactly();

        (await service.PlanAsync(client, item, 0, null)).Refusal.Should().Be(ResultCode.CoolTime);
        Lines(connection).Should().Contain(line => line.Contains("@2932")).And.Contain(line => line.Contains("@2931"));
        (await service.PlanAsync(client, Item(ItemEffectInstant.CastWorldState, 1800, state: 9947, level: 1, seconds: 1800), 0, null))
            .Refusal.Should().Be(ResultCode.Success, "each blessing has its own delay");
    }

    [Test]
    public async Task A_creature_ticket_needs_ones_own_creature()
    {
        var (client, _, _) = Player(Me, "Tester");
        A.CallTo(() => _creatures.CheckRenameByItem(client, 70, "Rex1")).Returns(ResultCode.AccessDenied);
        (await Service().PlanAsync(client, Item(ItemEffectInstant.RenameSummon), 70, "Rex1")).Refusal.Should().Be(ResultCode.AccessDenied);
        A.CallTo(() => _creatures.FindOwnSummonOut(client, 70)).Returns(null);
        (await Service().PlanAsync(client, Item(ItemEffectInstant.ResetSummonSkill), 70, null)).Refusal.Should().Be(ResultCode.AccessDenied);
    }

    [Test]
    public async Task The_tickets_of_the_lua_do_what_their_script_says()
    {
        var (client, info, connection) = Player(Me, "Tester");
        var none = (ItemEffectInstant)0;
        IReadOnlyDictionary<string, string> flags = new Dictionary<string, string>();
        A.CallTo(() => _characters.GetFlagsAsync("Tester")).ReturnsLazily(() => Task.FromResult(flags));
        var reset = Item(none, script: ItemEffectService.ResetCountScript);
        (await Service().PlanAsync(client, reset, 0, null)).Refusal.Should().Be(ResultCode.NotActable, "the counter is already at zero");

        flags = new Dictionary<string, string> { ["reset_count"] = "3" };
        A.CallTo(() => _characters.RemoveFlagAsync("Tester", "reset_count")).Returns(Task.FromResult(true));
        var plan = await Service().PlanAsync(client, reset, 0, null);
        (await plan.Commit()).Should().BeTrue();
        await plan.After();
        Lines(connection).Should().Contain(line => line.Contains("@90604807"));

        await (await Service().PlanAsync(client, Item(none, script: ItemEffectService.UseItemScript,
            id: ItemEffectService.AuctionTicket), 0, null)).After();
        connection.Sent.Should().Contain(f => BitConverter.ToUInt16(f, 4) == (ushort)GamePackets.TM_SC_DIALOG);

        (await Service().PlanAsync(client, Item(none, script: "delete_all()"), 0, null)).Refusal
            .Should().Be(ResultCode.NotActable, "a script the server does not know is never spent");
    }

    // ---- around the effect: the item ----

    private (ItemUseService Service, GameClient Client, ConnectionInfo Info, StorageTestHarness.FrameConnection Connection) Use(
        IItemEffectService effects, ItemUseFields fields, int flags = 0)
    {
        var (client, info, connection) = Player(Me, "Tester");
        var catalog = A.Fake<IItemUseCatalog>();
        ItemUseFields ignored;
        A.CallTo(() => catalog.TryGetUseFields(fields.Id, out ignored)).Returns(true).AssignsOutAndRefParameters(fields);
        A.CallTo(() => catalog.IsConsumedOnUse(fields.Id)).Returns(true);
        A.CallTo(() => catalog.UseFlags(fields.Id)).Returns(flags);
        A.CallTo(() => _characters.GetItemByHandleAsync("Tester", 200)).Returns(Task.FromResult(
            new ItemEntity { WearInfo = ItemWearType.None, Id = 200, ItemResourceId = fields.Id, Amount = 1 }));
        A.CallTo(() => _characters.ConsumeItemAsync("Tester", 200, 1)).Returns(Task.FromResult<long?>(0));
        A.CallTo(() => _characters.AddItemAsync("Tester", fields.Id, 1)).Returns(Task.FromResult(
            new ItemEntity { WearInfo = ItemWearType.None, Id = 201, ItemResourceId = fields.Id, Amount = 1 }));
        return (new ItemUseService(_characters, catalog, A.Fake<IPetSummonService>(), _states, _stats, effects: effects),
            client, info, connection);
    }

    private static ResultCode Answer(StorageTestHarness.FrameConnection connection) => (ResultCode)connection.Sent
        .Where(f => BitConverter.ToUInt16(f, 4) == 0 && BitConverter.ToUInt16(f, 7) == (ushort)GamePackets.TM_CS_USE_ITEM)
        .Select(f => BitConverter.ToUInt16(f, 9)).Last();

    [Test]
    public async Task An_item_that_does_nothing_here_is_kept()
    {
        var (service, client, _, connection) = Use(Service(), Item(0));
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, 1));
        Answer(connection).Should().Be(ResultCode.NotActable);

        A.CallTo(() => _states.IsUnknownItemSkill(6092)).Returns(true);
        (service, client, _, connection) = Use(Service(), Item(ItemEffectInstant.Skill, 6092, 1));
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, 1));
        Answer(connection).Should().Be(ResultCode.NotActable);
        A.CallTo(() => _characters.ConsumeItemAsync(A<string>._, A<uint>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task An_effect_that_fails_gives_the_item_back()
    {
        var effects = A.Fake<IItemEffectService>();
        A.CallTo(() => effects.PlanAsync(A<GameClient>._, A<ItemUseFields>._, A<uint>._, A<string>._))
            .Returns(Task.FromResult(new ItemEffectPlan(ResultCode.Success, () => Task.FromResult(false), null, 500)));
        var (service, client, info, connection) = Use(effects, Item(ItemEffectInstant.RenameCharacter));
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, 1, "Renamed"));
        Answer(connection).Should().Be(ResultCode.Unknown);
        A.CallTo(() => _characters.AddCopyAsync("Tester", A<ItemEntity>.That.Matches(item => item.ItemResourceId == 900000), 1)).MustHaveHappenedOnceExactly();
        info.CharacterGold.Should().Be(0);
        info.TryExpectGold(GoldRules.MaxCarried, GoldRules.MaxCarried).Should().BeTrue("nothing is expected any more");
    }

    [Test]
    public async Task An_item_that_left_the_bag_meanwhile_has_no_effect()
    {
        var done = false;
        var effects = A.Fake<IItemEffectService>();
        A.CallTo(() => effects.PlanAsync(A<GameClient>._, A<ItemUseFields>._, A<uint>._, A<string>._))
            .Returns(Task.FromResult(new ItemEffectPlan(ResultCode.Success, () => Task.FromResult(done = true))));
        var (service, client, _, connection) = Use(effects, Item(ItemEffectInstant.RenameCharacter));
        A.CallTo(() => _characters.ConsumeItemAsync("Tester", 200, 1)).Returns(Task.FromResult<long?>(null));
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, 1, "Renamed"));
        done.Should().BeFalse();
        Answer(connection).Should().Be(ResultCode.NotExist);
        A.CallTo(() => _characters.AddItemAsync(A<string>._, A<int>._, A<long>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_recovery_scroll_heals_the_one_it_is_used_on()
    {
        const int targetUse = 1 << (int)ItemUseFlag.TargetUse;
        var scroll = Item(ItemEffectInstant.Skill, 6022, 1) with
        {
            RecoverySkills = new[] { new ItemRecoverySkill(6022, (int)SkillEffectType.AddHpByItem, 80) }
        };
        var (service, client, info, connection) = Use(Service(), scroll, targetUse);
        A.CallTo(() => _states.CheckRecoveryTarget(client, Friend)).Returns(ResultCode.TooFar);
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, Friend));
        Answer(connection).Should().Be(ResultCode.TooFar);
        A.CallTo(() => _characters.ConsumeItemAsync(A<string>._, A<uint>._, A<long>._)).MustNotHaveHappened();

        A.CallTo(() => _states.CheckRecoveryTarget(client, Friend)).Returns(ResultCode.Success);
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, Friend));
        A.CallTo(() => _states.Recover(client, Friend, 80, 0)).MustHaveHappenedOnceExactly();
        info.CharacterHp.Should().Be(100, "the user is not the one who is healed");

        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, Me));
        info.CharacterHp.Should().Be(180);
    }

    [TestCase(51, ResultCode.LimitMax)]
    [TestCase(4, ResultCode.LimitMin)]
    [TestCase(null, ResultCode.NotExist)]
    [TestCase(50, ResultCode.Success)]
    public async Task A_scroll_for_a_beginner_judges_the_level_of_its_target(int? level, ResultCode expected)
    {
        var scroll = Item(ItemEffectInstant.Skill, 6047, 1) with { TargetMinLevel = 5, TargetMaxLevel = 50 };
        var (service, client, _, connection) = Use(Service(), scroll, 1 << (int)ItemUseFlag.TargetUse);
        A.CallTo(() => _states.TargetLevel(client, Friend)).Returns(level);
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, Friend));
        Answer(connection).Should().Be(expected);
    }

    [Test]
    public async Task The_taming_scroll_is_spent_by_the_taming_it_starts()
    {
        Action<GameClient> fire = null;
        A.CallTo(() => _states.IsCastItemSkill(BuffCatalog.TamingSkill)).Returns(true);
        A.CallTo(() => _states.CastItemSkill(A<GameClient>._, BuffCatalog.TamingSkill, 20, 0x40000001, 200, A<Action<GameClient>>._))
            .Invokes(call => fire = call.GetArgument<Action<GameClient>>(5)).Returns(ResultCode.Success);
        var (service, client, _, _) = Use(Service(), Item(ItemEffectInstant.Skill, BuffCatalog.TamingSkill, 20));
        await service.UseAsync(client, new GameActionPackets.UseItemRequest(200, 0x40000001));
        A.CallTo(() => _characters.ConsumeItemAsync(A<string>._, A<uint>._, A<long>._)).MustNotHaveHappened();

        fire(client);
        A.CallTo(() => _characters.ConsumeItemAsync("Tester", 200, 1)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _creatures.AbandonTaming(client)).MustNotHaveHappened();

        A.CallTo(() => _characters.ConsumeItemAsync("Tester", 200, 1)).Returns(Task.FromResult<long?>(null));
        fire(client);
        A.CallTo(() => _creatures.AbandonTaming(client)).MustHaveHappenedOnceExactly();
    }
}
