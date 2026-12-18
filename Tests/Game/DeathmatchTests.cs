using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Maps;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Compete;
using Navislamia.Game.Services.Death;
using Navislamia.Game.Services.Deathmatch;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Huntaholic;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>Deathmatch (lots D1–D6): 4250/4251/4252/4253, zone states, PvP, 513 type 4, restrictions, and healing prop 126001.</summary>
[TestFixture]
public class DeathmatchTests
{
    private const float DmX = 204129f;
    private const float DmY = 86584f;
    private const float TownX = 116542f;
    private const float TownY = 58190f;

    private static DeathmatchCatalog NewCatalog() =>
        new(DeathmatchCatalog.LoadEmbedded(), pointCheck: (x, y) => x >= 195000f && x <= 210000f && y >= 80000f && y <= 115000f);

    private static GameClient NewClient(uint handle, string name, float x, float y, int level = 100,
        IDeathmatchService? deathmatch = null, ICharacterService? characters = null,
        IPlayerVisibilityService? visibility = null)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()),
            characterService: characters, playerVisibilityService: visibility, deathmatchService: deathmatch);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = handle;
        info.CharacterName = name;
        info.CharacterLevel = level;
        info.CharacterRace = 4;
        info.CharacterJob = StatCatalogTestFactory.KnownJob;
        info.Appearance = new PlayerAppearance { Race = 4 };
        info.CharacterHp = 1000;
        info.CharacterMaxHp = 1000;
        info.CharacterMp = 500;
        info.RespawnX = (int)TownX;
        info.RespawnY = (int)TownY;
        StorageTestHarness.StandAt(client, x, y);
        return client;
    }

    private static List<byte[]> SentOf(GameClient client) =>
        ((StorageTestHarness.FrameConnection)client.Connection).Sent;

    private static (ushort Id, ushort RequestId, ushort Result) LastResult(GameClient client)
    {
        var frame = SentOf(client).Last(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_RESULT);
        return (BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(7, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9, 2)));
    }

    // ---- D1: catalog, 4250/4251, skills 64816/64817/64827 ------------------------------------------------------

    [Test]
    public void Embedded_catalog_loads_all_eight_official_zones()
    {
        var catalog = new DeathmatchCatalog();
        catalog.Zones.Should().HaveCount(8);
        catalog.Zones.Count(z => z.Type == DeathmatchRules.RankedType).Should().Be(7);
        catalog.Zones.Count(z => z.Type == DeathmatchRules.FreeType).Should().Be(1);
        catalog.Zones.Should().OnlyContain(z => z.Spawns.Length >= 3);
    }

    [TestCase(1, 1, 1)]
    [TestCase(1, 19, 1)]
    [TestCase(1, 20, 2)]
    [TestCase(1, 79, 3)]
    [TestCase(1, 99, 4)]
    [TestCase(1, 119, 5)]
    [TestCase(1, 149, 6)]
    [TestCase(1, 150, 7)]
    [TestCase(1, 300, 7)]
    [TestCase(2, 1, 8)]
    [TestCase(2, 180, 8)]
    public void TryGetZone_matches_each_ranked_bracket_and_the_free_zone(int type, int level, int expectedZoneId)
    {
        var catalog = new DeathmatchCatalog();
        catalog.TryGetZone(type, level, out var zone).Should().BeTrue();
        zone.Id.Should().Be(expectedZoneId);
    }

    [Test]
    public void IsInDeathmatch_checks_WorldLocation_type_11_through_map_service()
    {
        var maps = A.Fake<IMapService>();
        var locations = A.Fake<IWorldLocationService>();
        A.CallTo(() => maps.GetLocationId(DmX, DmY)).Returns(120601);
        A.CallTo(() => maps.GetLocationId(TownX, TownY)).Returns(100101);
        var dmLoc = new WorldLocation(120601, DeathmatchRules.LocationType, 12, 6, 0);
        var townLoc = new WorldLocation(100101, 1, 10, 1, 0);
        A.CallTo(() => locations.TryGet(120601, out dmLoc)).Returns(true).AssignsOutAndRefParameters(dmLoc);
        A.CallTo(() => locations.TryGet(100101, out townLoc)).Returns(true).AssignsOutAndRefParameters(townLoc);

        var catalog = new DeathmatchCatalog(maps, locations);
        catalog.IsInDeathmatch(DmX, DmY).Should().BeTrue();
        catalog.IsInDeathmatch(TownX, TownY).Should().BeFalse();
    }

    [Test]
    public void Enter_4250_types_1_and_2_cast_64816_and_64817_and_fire_warps_to_arena()
    {
        var catalog = NewCatalog();
        var warp = A.Fake<IWarpService>();
        var casts = A.Fake<ISkillCastService>();
        var parties = A.Fake<IPartyService>();
        var stats = A.Fake<IStatService>();
        A.CallTo(() => casts.CastInstanceGameSkill(A<GameClient>._, A<int>._)).Returns(ResultCode.Success);

        var events = new DeathmatchEvents();
        var service = new DeathmatchService(catalog, warp, casts, parties, stats, A.Fake<ICharacterService>(),
            A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events, random: new Random(1));
        var client = NewClient(1, "Fighter", TownX, TownY, level: 85);

        service.InstanceGameEnter(client, DeathmatchRules.RankedType);
        A.CallTo(() => parties.LeaveForInstanceGame(client)).MustHaveHappenedOnceExactly();
        A.CallTo(() => casts.CastInstanceGameSkill(client, DeathmatchRules.RankedWarpSkill)).MustHaveHappenedOnceExactly();
        LastResult(client).Result.Should().Be((ushort)ResultCode.Success);

        events.FireInstanceSkill(client, DeathmatchRules.RankedWarpSkill).Should().Be(ResultCode.Success);
        A.CallTo(() => warp.Warp(client, A<float>.That.Matches(x => x >= 203000 && x <= 207000),
            A<float>.That.Matches(y => y >= 100000 && y <= 103000), 0)).MustHaveHappenedOnceExactly();

        // Free zone (type 2 -> skill 64817)
        service.InstanceGameEnter(client, DeathmatchRules.FreeType);
        A.CallTo(() => casts.CastInstanceGameSkill(client, DeathmatchRules.FreeWarpSkill)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void Enter_4250_refuses_when_already_in_deathmatch_in_huntaholic_or_dead()
    {
        var catalog = NewCatalog();
        var huntaholic = A.Fake<IHuntaholicCatalog>();
        var service = new DeathmatchService(catalog, A.Fake<IWarpService>(), A.Fake<ISkillCastService>(),
            A.Fake<IPartyService>(), A.Fake<IStatService>(), A.Fake<ICharacterService>(),
            A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), huntaholic: huntaholic);

        // Already in DM
        var inDm = NewClient(1, "A", DmX, DmY);
        service.InstanceGameEnter(inDm, DeathmatchRules.FreeType);
        LastResult(inDm).Result.Should().Be((ushort)ResultCode.NotActableInDeathmatch);

        // In HuntaHolic
        A.CallTo(() => huntaholic.GetHuntaholicId(500f, 500f)).Returns(1);
        var inHunta = NewClient(2, "B", 500f, 500f);
        service.InstanceGameEnter(inHunta, DeathmatchRules.FreeType);
        LastResult(inHunta).Result.Should().Be((ushort)ResultCode.NotActableInHuntaholic);

        // Dead
        var dead = NewClient(4, "D", TownX, TownY);
        StorageTestHarness.Session(dead).CharacterHp = 0;
        service.InstanceGameEnter(dead, DeathmatchRules.FreeType);
        LastResult(dead).Result.Should().Be((ushort)ResultCode.NotActable);
    }

    private static (DeathmatchService Service, DeathmatchEvents Events, IWarpService Warp, IPartyService Parties, DungeonRooms Rooms)
        NewEntryService(short locationType = 2, ICharacterService? characters = null)
    {
        var casts = A.Fake<ISkillCastService>();
        A.CallTo(() => casts.CastInstanceGameSkill(A<GameClient>._, A<int>._)).Returns(ResultCode.Success);
        var parties = A.Fake<IPartyService>();
        A.CallTo(() => parties.PartyIdOf(A<GameClient>._)).Returns(0);
        A.CallTo(() => parties.DungeonParty(A<GameClient>._)).Returns(null);
        var locations = A.Fake<IWorldLocationService>();
        var here = new WorldLocation(100, locationType, 0, 0, 0);
        A.CallTo(() => locations.TryGet(A<int>._, out here)).Returns(true).AssignsOutAndRefParameters(here);
        var warp = A.Fake<IWarpService>();
        var rooms = new DungeonRooms();
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 2000, MaxMp = 1000 }, new StatBlock()));
        var events = new DeathmatchEvents();
        var service = new DeathmatchService(NewCatalog(), warp, casts, parties, stats,
            characters ?? A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(),
            events, locations: locations, dungeonRooms: rooms);
        return (service, events, warp, parties, rooms);
    }

    private static void Visit(DungeonRooms rooms, DungeonRoomKind kind, GameClient client)
    {
        var room = rooms.Create(new DungeonRoomKey(kind, 1, 1), 0, 0, 0, Array.Empty<MonsterSpawnPoint>());
        rooms.Join(client, room).Should().BeTrue();
    }

    [Test]
    public void Enter_4250_is_accepted_with_the_pk_mode_on()
    {
        var (service, _, _, _, _) = NewEntryService();
        var pk = NewClient(3, "C", TownX, TownY);
        StorageTestHarness.Session(pk).PkMode = true;

        service.InstanceGameEnter(pk, DeathmatchRules.FreeType);

        LastResult(pk).Result.Should().Be((ushort)ResultCode.Success);
    }

    [TestCase((short)12, ResultCode.NotActableInSecretDungeon)]
    [TestCase((short)14, ResultCode.NotActableInInstanceDungeon)]
    public void Enter_4250_is_refused_from_a_secret_or_an_instance_dungeon(short locationType, ResultCode expected)
    {
        var (service, events, _, _, _) = NewEntryService(locationType);
        var client = NewClient(1, "Diver", TownX, TownY);
        StorageTestHarness.Session(client).LocationId = 100;

        service.InstanceGameEnter(client, DeathmatchRules.RankedType);

        LastResult(client).Result.Should().Be((ushort)expected);
        events.FireInstanceSkill(client, DeathmatchRules.RankedWarpSkill).Should().Be(expected, "the spell judges it again");
    }

    [Test]
    public void Enter_4250_is_refused_from_the_abaddon()
    {
        var (service, _, _, _, _) = NewEntryService();
        var client = NewClient(1, "Fallen", TownX, TownY);
        StorageTestHarness.Session(client).LocationId = 110900;

        service.InstanceGameEnter(client, DeathmatchRules.FreeType);

        LastResult(client).Result.Should().Be((ushort)ResultCode.PKLimit);
    }

    [TestCase(DungeonRoomKind.Raid, ResultCode.NotActableInSiegeOrRaid)]
    [TestCase(DungeonRoomKind.Siege, ResultCode.NotActableInSiegeOrRaid)]
    [TestCase(DungeonRoomKind.Instance, ResultCode.NotActableInInstanceDungeon)]
    public void Enter_4250_is_refused_from_a_dungeon_room(DungeonRoomKind kind, ResultCode expected)
    {
        var (service, _, _, parties, rooms) = NewEntryService();
        var client = NewClient(1, "Raider", TownX, TownY);
        Visit(rooms, kind, client);

        service.InstanceGameEnter(client, DeathmatchRules.FreeType);

        LastResult(client).Result.Should().Be((ushort)expected);
        A.CallTo(() => parties.LeaveForInstanceGame(client)).MustNotHaveHappened();
    }

    [TestCase(1, ResultCode.NotActableInSiegeOrRaid)]
    [TestCase(2, ResultCode.NotActableInSiegeOrRaid)]
    [TestCase(0, ResultCode.Success)]
    public void Enter_4250_is_refused_while_a_member_of_the_attack_team_is_in_a_raid(int partyType, ResultCode expected)
    {
        var (service, _, _, parties, rooms) = NewEntryService();
        var client = NewClient(1, "Waiting", TownX, TownY);
        var raider = NewClient(2, "Raider", TownX, TownY);
        Visit(rooms, DungeonRoomKind.Raid, raider);
        A.CallTo(() => parties.DungeonParty(client)).Returns(
            new DungeonParty(5, 1, new uint[] { 1, 2 }, new[] { client, raider }, Type: partyType));

        service.InstanceGameEnter(client, DeathmatchRules.FreeType);

        LastResult(client).Result.Should().Be((ushort)expected);
    }

    [Test]
    public async Task Leaving_the_arena_goes_back_to_where_the_player_entered_from()
    {
        var options = await SeedAsync(new CharacterEntity
        {
            Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Walker", FlagList = new[] { "rx:116542", "ry:58190", "kill:3" }
        });
        var (_, events, warp, _, _) = NewEntryService(characters: Characters(options));
        var client = NewClient(1, "Walker", 120000, 61000);

        events.FireInstanceSkill(client, DeathmatchRules.FreeWarpSkill).Should().Be(ResultCode.Success);
        await FlagsShould(options, flags => flags.Should().BeEquivalentTo("rx:116542", "ry:58190", "kill:3", "hx:120000", "hy:61000"));

        StorageTestHarness.StandAt(client, DmX, DmY);
        events.AfterWarp(client, wasInDeathmatch: false, DmX, DmY);
        events.FireInstanceSkill(client, DeathmatchRules.ExitSkill).Should().Be(ResultCode.Success);
        A.CallTo(() => warp.Warp(client, 120000, 61000, 0)).MustHaveHappenedOnceExactly();

        events.BeforeWarp(client, 120000, 61000);
        await FlagsShould(options, flags => flags.Should().BeEquivalentTo("rx:116542", "ry:58190", "kill:3"));

        // The entry is used once: an arena reached another way (a staff warp) gives the return point.
        events.FireInstanceSkill(client, DeathmatchRules.ExitSkill).Should().Be(ResultCode.Success);
        A.CallTo(() => warp.Warp(client, TownX, TownY, 0)).MustHaveHappenedOnceExactly();
    }

    private static async Task<DbContextOptions<TelecasterContext>> SeedAsync(CharacterEntity character)
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        await using var db = new TelecasterContext(options);
        db.Characters.Add(character);
        await db.SaveChangesAsync();
        return options;
    }

    private static CharacterService Characters(DbContextOptions<TelecasterContext> options) =>
        new(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options), new CharacterGate(),
            NullLogger<CharacterService>.Instance);

    /// <summary>The write is not awaited by the game, so it is given up to two seconds to land.</summary>
    private static async Task FlagsShould(DbContextOptions<TelecasterContext> options, Action<string[]> assertion)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var db = new TelecasterContext(options);
            var flags = (await db.Characters.AsNoTracking().SingleAsync()).FlagList;
            try
            {
                assertion(flags);
                return;
            }
            catch (Exception) when (attempt < 100)
            {
                await Task.Delay(20);
            }
        }
    }

    [Test]
    public void Exit_4251_without_a_known_entry_casts_64827_and_warps_to_the_return_point()
    {
        var catalog = NewCatalog();
        var warp = A.Fake<IWarpService>();
        var casts = A.Fake<ISkillCastService>();
        A.CallTo(() => casts.CastInstanceGameSkill(A<GameClient>._, DeathmatchRules.ExitSkill)).Returns(ResultCode.Success);
        var events = new DeathmatchEvents();
        var service = new DeathmatchService(catalog, warp, casts, A.Fake<IPartyService>(), A.Fake<IStatService>(),
            A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events);

        var client = NewClient(1, "ExitPlayer", DmX, DmY);
        service.InstanceGameExit(client);
        A.CallTo(() => casts.CastInstanceGameSkill(client, DeathmatchRules.ExitSkill)).MustHaveHappenedOnceExactly();

        events.FireInstanceSkill(client, DeathmatchRules.ExitSkill).Should().Be(ResultCode.Success);
        A.CallTo(() => warp.Warp(client, TownX, TownY, 0)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void Wire_frames_4250_4251_and_4252_reach_deathmatch_and_4253_returns_real_scores()
    {
        static byte[] Frame(GamePackets id, params byte[] payload)
        {
            var frame = new byte[7 + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)frame.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)id);
            frame[6] = (byte)frame.Take(6).Sum(b => b);
            payload.CopyTo(frame, 7);
            return frame;
        }

        var dm = A.Fake<IDeathmatchService>();
        A.CallTo(() => dm.IsInDeathmatch(A<GameClient>._)).Returns(true);
        var enter = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(enter, DeathmatchRules.FreeType);
        var stream = Frame(GamePackets.TM_CS_INSTANCE_GAME_ENTER, enter)
            .Concat(Frame(GamePackets.TM_CS_INSTANCE_GAME_EXIT))
            .Concat(Frame(GamePackets.TM_CS_INSTANCE_GAME_SCORE_REQUEST))
            .ToArray();

        var connection = new StorageTestHarness.FrameConnection(stream);
        var client = StorageTestHarness.NewGameClient(connection, deathmatchService: dm);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 10;
        info.DeathmatchKills = 17;
        info.DeathmatchDeaths = 4;

        client.OnDataReceived(stream.Length);

        A.CallTo(() => dm.InstanceGameEnter(client, DeathmatchRules.FreeType)).MustHaveHappenedOnceExactly();
        A.CallTo(() => dm.InstanceGameExit(client)).MustHaveHappenedOnceExactly();
        var score = connection.Sent.Single(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_INSTANCE_GAME_SCORE_REQUEST);
        score.Length.Should().Be(23);
        BinaryPrimitives.ReadUInt32LittleEndian(score.AsSpan(15, 4)).Should().Be(17u);
        BinaryPrimitives.ReadUInt32LittleEndian(score.AsSpan(19, 4)).Should().Be(4u);
    }

    // ---- D2: zone enter/exit state lifecycle, item purge, login relocation -------------------------------------

    [Test]
    public async Task Entering_and_leaving_deathmatch_isolates_buffs_fills_vitals_grants_201085_and_purges_dm_items()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        await using (var db = new TelecasterContext(options))
        {
            db.Characters.Add(new CharacterEntity
            {
                Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Hero", Race = 4, Lv = 100,
                Items = new List<ItemEntity>
                {
                    new() { Id = 100, ItemResourceId = 3620105, Amount = 3, Idx = 0, WearInfo = ItemWearType.None },
                    new() { Id = 101, ItemResourceId = 603001, Amount = 1, Idx = 1, WearInfo = ItemWearType.None }
                }
            });
            await db.SaveChangesAsync();
        }

        var characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), NullLogger<CharacterService>.Instance);
        var useCatalog = A.Fake<IItemUseCatalog>();
        A.CallTo(() => useCatalog.UseFlags(3620105)).Returns(1 << (int)ItemUseFlag.UsableInOnlyDeathmatch);
        A.CallTo(() => useCatalog.UseFlags(603001)).Returns(0);

        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.GetRule(9004)).Returns(new StateRule(9004, Array.Empty<int>(), 0, StateTimeType.NotErasableOnEnterDeathmatch, 0, Array.Empty<decimal>()));
        A.CallTo(() => stateCatalog.GetRule(1001)).Returns(new StateRule(1001, Array.Empty<int>(), 0, StateTimeType.EraseOnDead, 0, Array.Empty<decimal>()));
        A.CallTo(() => stateCatalog.GetRule(DeathmatchRules.ProtectingStateId)).Returns(new StateRule(DeathmatchRules.ProtectingStateId, Array.Empty<int>(), 0, StateTimeType.EraseOnQuitDeathmatch, 0, Array.Empty<decimal>()));
        A.CallTo(() => stateCatalog.GetRule(201065)).Returns(new StateRule(201065, Array.Empty<int>(), 0, StateTimeType.EraseOnQuitDeathmatch, 0, Array.Empty<decimal>()));

        var statService = A.Fake<IStatService>();
        A.CallTo(() => statService.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 2000, MaxMp = 1000 }, new StatBlock()));

        var events = new DeathmatchEvents();
        var casts = new SkillCastService(A.Fake<IBuffCatalog>(), statService, stateCatalog,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(),
            A.Fake<IWarpService>(), runTicks: false, deathmatch: events);

        var catalog = NewCatalog();
        var service = new DeathmatchService(catalog, A.Fake<IWarpService>(), casts, A.Fake<IPartyService>(), statService,
            characters, useCatalog, A.Fake<IPlayerVisibilityService>(), events);

        var client = NewClient(1, "Hero", TownX, TownY);
        var info = StorageTestHarness.Session(client);
        info.CharacterHp = 400;
        info.CharacterMp = 150;
        casts.ApplyState(client, 9004, 1, 10000);
        casts.ApplyState(client, 1001, 2, 5000);

        // Enter Deathmatch
        events.BeforeWarp(client, DmX, DmY);
        StorageTestHarness.StandAt(client, DmX, DmY);
        events.AfterWarp(client, wasInDeathmatch: false, DmX, DmY);

        info.CharacterHp.Should().Be(2000);
        info.CharacterMp.Should().Be(1000);
        lock (info.BuffLock)
        {
            info.ActiveBuffs.Select(b => b.StateId).Should().Contain(9004)
                .And.Contain(DeathmatchRules.ProtectingStateId)
                .And.NotContain(1001);
        }

        // Gain a DM-only buff while inside
        casts.ApplyState(client, 201065, 1, 3000);

        // Leave Deathmatch
        events.BeforeWarp(client, TownX, TownY);
        StorageTestHarness.StandAt(client, TownX, TownY);
        events.AfterWarp(client, wasInDeathmatch: true, TownX, TownY);
        await Task.Delay(50);

        info.CharacterHp.Should().Be(400);
        info.CharacterMp.Should().Be(150);
        lock (info.BuffLock)
        {
            info.ActiveBuffs.Select(b => b.StateId).Should().Contain(9004)
                .And.NotContain(1001, "a state lost at the entry is not given back, only the HP and MP are")
                .And.NotContain(DeathmatchRules.ProtectingStateId)
                .And.NotContain(201065);
        }

        await using (var db = new TelecasterContext(options))
        {
            var kept = (await db.Items.ToListAsync()).Select(i => i.Id).ToArray();
            kept.Should().Equal(101);
        }
    }

    [Test]
    public void An_aura_stays_on_through_the_arena_and_can_still_be_switched_off()
    {
        const int auraSkill = 7001, auraState = 42, group = 3;
        var fields = new CastableBuffFields(auraSkill, SkillCastKind.Aura, auraState, group, new decimal[20],
            60, 0, 2, 0, 10, 0, 0, 0, 0, 0, 0, 0, EffectType: 701, Target: 1, CastRange: 20, ValidRange: 10, UseOnNeutral: false);
        var buffCatalog = A.Fake<IBuffCatalog>();
        A.CallTo(() => buffCatalog.TryGet(auraSkill, out fields)).Returns(true).AssignsOutAndRefParameters(fields);
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.Exists(A<int>._)).Returns(true);
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 2000, MaxMp = 1000 }, new StatBlock()));
        var events = new DeathmatchEvents();
        var casts = new SkillCastService(buffCatalog, stats, states,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false, deathmatch: events);
        _ = new DeathmatchService(NewCatalog(), A.Fake<IWarpService>(), casts, A.Fake<IPartyService>(), stats,
            A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events);
        var client = NewClient(1, "Singer", TownX, TownY);
        var info = StorageTestHarness.Session(client);
        info.LearnedSkills[auraSkill] = 1;
        void Toggle() => casts.Cast(client, new GameActionPackets.SkillRequest(auraSkill, 1, 1, 0, 0, 0, 0, 1));
        Toggle();
        info.ActiveAuras.Should().ContainKey(group);

        events.BeforeWarp(client, DmX, DmY);
        StorageTestHarness.StandAt(client, DmX, DmY);
        events.AfterWarp(client, wasInDeathmatch: false, DmX, DmY);
        info.ActiveBuffs.Should().Contain(b => b.StateId == auraState, "the official removal skips the auras");
        events.BeforeWarp(client, TownX, TownY);
        StorageTestHarness.StandAt(client, TownX, TownY);
        events.AfterWarp(client, wasInDeathmatch: true, TownX, TownY);
        info.SkillCooldowns.Clear();
        Toggle();

        info.ActiveAuras.Should().BeEmpty();
        info.ActiveBuffs.Should().NotContain(b => b.StateId == auraState);
    }

    [TestCase(1800f, 1800f, (byte)10, TestName = "Login_keeps_the_huntaholic_lobby_layer")]
    [TestCase(TownX, TownY, (byte)0, TestName = "Login_keeps_the_return_point_given_to_an_unknown_position")]
    public async Task Login_outside_the_arena_keeps_the_placement_decided_before(float x, float y, byte layer)
    {
        var (service, _, _, _, _) = NewEntryService();
        // What the character row says is not where the earlier steps placed it.
        var character = new CharacterEntity { CharacterName = "Back", Position = new[] { 0, 0, 0 }, Layer = 0 };

        (await service.PlaceAtLoginAsync(character, x, y, layer, (int)TownX, (int)TownY)).Should().Be((x, y, layer));
    }

    [Test]
    public async Task Login_in_the_arena_goes_back_to_where_the_player_entered_from()
    {
        var options = await SeedAsync(new CharacterEntity
        {
            Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Dropped",
            FlagList = new[] { "rx:116542", "ry:58190", "hx:120000", "hy:61000" }
        });
        var (service, _, _, _, _) = NewEntryService(characters: Characters(options));
        CharacterEntity loaded;
        using (var repo = new CharacterRepositoryFactory(options).Create())
            loaded = await repo.GetCharacterByNameWithItemsAsync("Dropped");

        (await service.PlaceAtLoginAsync(loaded, DmX, DmY, 0, (int)TownX, (int)TownY))
            .Should().Be((120000f, 61000f, (byte)0));

        await FlagsShould(options, flags => flags.Should().BeEquivalentTo("rx:116542", "ry:58190"));
    }

    [Test]
    public async Task Login_elsewhere_forgets_a_stale_entry_without_using_it()
    {
        var options = await SeedAsync(new CharacterEntity
        {
            Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Crashed", FlagList = new[] { "hx:120000", "hy:61000", "dead:2" }
        });
        var (service, _, _, _, _) = NewEntryService(characters: Characters(options));
        var loaded = new CharacterEntity { CharacterName = "Crashed", FlagList = new[] { "hx:120000", "hy:61000", "dead:2" } };

        (await service.PlaceAtLoginAsync(loaded, 5000, 6000, 0, (int)TownX, (int)TownY)).Should().Be((5000f, 6000f, (byte)0));

        await FlagsShould(options, flags => flags.Should().BeEquivalentTo("dead:2"));
    }

    [Test]
    public async Task Login_relocates_out_of_deathmatch_and_purges_dm_items_and_states()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        await using (var db = new TelecasterContext(options))
        {
            db.Characters.Add(new CharacterEntity
            {
                Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Relog", Race = 4, Lv = 100,
                Position = new[] { (int)DmX, (int)DmY, 0 },
                Items = new List<ItemEntity>
                {
                    new() { Id = 200, ItemResourceId = 3620105, Amount = 1, Idx = 0, WearInfo = ItemWearType.None }
                }
            });
            await db.SaveChangesAsync();
        }

        var characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), NullLogger<CharacterService>.Instance);
        var useCatalog = A.Fake<IItemUseCatalog>();
        A.CallTo(() => useCatalog.UseFlags(3620105)).Returns(1 << (int)ItemUseFlag.UsableInOnlyDeathmatch);
        var casts = A.Fake<ISkillCastService>();

        var service = new DeathmatchService(NewCatalog(), A.Fake<IWarpService>(), casts, A.Fake<IPartyService>(),
            A.Fake<IStatService>(), characters, useCatalog, A.Fake<IPlayerVisibilityService>());

        CharacterEntity loaded;
        using (var repo = new CharacterRepositoryFactory(options).Create())
            loaded = await repo.GetCharacterByNameWithItemsAsync("Relog");

        var (x, y, layer) = await service.PlaceAtLoginAsync(loaded, DmX, DmY, 0, (int)TownX, (int)TownY);
        x.Should().Be(TownX);
        y.Should().Be(TownY);
        layer.Should().Be(0);
        loaded.Items.Should().BeEmpty();

        var client = NewClient(1, "Relog", TownX, TownY);
        service.PurgeStatesOnLogin(client);
        A.CallTo(() => casts.RemoveStatesWithTimeFlag(client, StateTimeType.EraseOnQuitDeathmatch)).MustHaveHappenedOnceExactly();
    }

    // ---- D3: PvP hostility, 201085 protection, kill heal 30%, scores, @9244 ------------------------------------

    [Test]
    public async Task Combat_in_deathmatch_makes_everyone_hostile_respects_201085_heals_killer_and_records_scores()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        await using (var db = new TelecasterContext(options))
        {
            db.Characters.AddRange(
                new CharacterEntity { Id = 1, AccountId = 1, AccountName = "A", CharacterName = "Winner", FlagList = new[] { "rx:116542", "ry:58190" } },
                new CharacterEntity { Id = 2, AccountId = 2, AccountName = "B", CharacterName = "Loser", FlagList = new[] { "rx:116542", "ry:58190" } });
            await db.SaveChangesAsync();
        }

        var characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), NullLogger<CharacterService>.Instance);
        var visibility = new PlayerVisibilityService(NullLogger<PlayerVisibilityService>.Instance);
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500 }, new StatBlock()));
        var leveling = A.Fake<ILevelingService>();
        var deathDrops = A.Fake<IDeathDropService>();
        var events = new DeathmatchEvents();
        var service = new DeathmatchService(NewCatalog(), A.Fake<IWarpService>(), A.Fake<ISkillCastService>(),
            A.Fake<IPartyService>(), stats, characters, A.Fake<IItemUseCatalog>(), visibility, events);

        var rulesMonitor = A.Fake<IOptionsMonitor<GameRuleOptions>>();
        A.CallTo(() => rulesMonitor.CurrentValue).Returns(new GameRuleOptions { PkServer = true });
        var combat = new CombatService(new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<IMonsterSpawnService>(),
            leveling, A.Fake<IGroundItemService>(), A.Fake<IRateService>(), stats, A.Fake<IStateCatalog>(),
            A.Fake<IPartyService>(), players: visibility, deathDrops: deathDrops,
            rules: rulesMonitor, runTicks: false, deathmatch: events);

        var winner = NewClient(1, "Winner", DmX, DmY, visibility: visibility);
        var loser = NewClient(2, "Loser", DmX + 5, DmY, visibility: visibility);
        var outsider = NewClient(3, "Outsider", TownX, TownY, visibility: visibility);
        visibility.EnterWorld(winner);
        visibility.EnterWorld(loser);
        visibility.EnterWorld(outsider);
        var farFighter = NewClient(4, "FarFighter", DmX + 3000, DmY, visibility: visibility);
        visibility.EnterWorld(farFighter);

        // Same guild & PK off -> still enemies in Deathmatch!
        StorageTestHarness.Session(winner).GuildId = 99;
        StorageTestHarness.Session(loser).GuildId = 99;
        combat.ArePlayerEnemies(winner, loser).Should().BeTrue();

        // Spawn protection 201085 blocks hostility in both directions.
        lock (StorageTestHarness.Session(loser).BuffLock)
            StorageTestHarness.Session(loser).ActiveBuffs.Add(new ActiveBuff(1, DeathmatchRules.ProtectingStateId, 0, 1, 0, 2000));
        combat.ArePlayerEnemies(winner, loser).Should().BeFalse();
        lock (StorageTestHarness.Session(loser).BuffLock)
            StorageTestHarness.Session(loser).ActiveBuffs.Clear();

        // Kill loser while winner is wounded (500/1000 HP, 100/500 MP -> +300 HP, +150 MP).
        StorageTestHarness.Session(winner).CharacterHp = 500;
        StorageTestHarness.Session(winner).CharacterMp = 100;
        StorageTestHarness.Session(loser).CharacterHp = 50;
        SentOf(winner).Clear();
        SentOf(loser).Clear();
        SentOf(outsider).Clear();
        SentOf(farFighter).Clear();

        combat.DamagePlayerByPlayer(winner, loser, 500, magical: false);
        await Task.Delay(60);

        StorageTestHarness.Session(winner).DeathmatchKills.Should().Be(1);
        StorageTestHarness.Session(loser).DeathmatchDeaths.Should().Be(1);
        StorageTestHarness.Session(winner).CharacterHp.Should().Be(800, "killer recovers 30% of 1000 max HP");
        StorageTestHarness.Session(winner).CharacterMp.Should().Be(250, "killer recovers 30% of 500 max MP");
        A.CallTo(() => leveling.ApplyDeathPenalty(loser)).MustNotHaveHappened();
        A.CallTo(() => deathDrops.DropOnDeathAsync(loser)).MustNotHaveHappened();

        // @9244 is a CHAT_NOTICE line around the loser: nobody else in the arena, nor outside, reads it.
        var expected = DeathmatchRules.KillAnnouncement("Winner", "Loser");
        var line = GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Notice, expected);
        SentOf(winner).Should().ContainSingle(p => p.SequenceEqual(line));
        SentOf(loser).Should().ContainSingle(p => p.SequenceEqual(line));
        foreach (var other in new[] { outsider, farFighter })
            SentOf(other).Should().NotContain(p => Encoding.UTF8.GetString(p).Contains(expected, StringComparison.Ordinal));

        // Scores persisted in FlagList alongside rx/ry.
        await using (var db = new TelecasterContext(options))
        {
            var w = await db.Characters.SingleAsync(c => c.CharacterName == "Winner");
            var l = await db.Characters.SingleAsync(c => c.CharacterName == "Loser");
            DeathmatchRules.ReadScores(w.FlagList).Should().Be((1, 0));
            DeathmatchRules.ReadScores(l.FlagList).Should().Be((0, 1));
            w.FlagList.Should().Contain("rx:116542").And.Contain("ry:58190");
        }
    }

    // ---- D4: Resurrection type 4 -------------------------------------------------------------------------------

    [Test]
    public void Resurrection_type_4_revives_at_arena_spawn_with_full_vitals_and_201085()
    {
        var warp = A.Fake<IWarpService>();
        var casts = A.Fake<ISkillCastService>();
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1500, MaxMp = 700 }, new StatBlock()));

        var events = new DeathmatchEvents();
        _ = new DeathmatchService(NewCatalog(), warp, casts, A.Fake<IPartyService>(), stats,
            A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events,
            random: new Random(1));

        var resurrection = new ResurrectionService(warp, stats, A.Fake<IStateCatalog>(), casts,
            A.Fake<ICharacterService>(), A.Fake<IResurrectionItemCatalog>(), deathmatch: events);

        // Inside Deathmatch -> succeeds
        var inside = NewClient(1, "DeadInDm", DmX, DmY);
        var info = StorageTestHarness.Session(inside);
        info.CharacterHp = 0;
        info.DeathmatchType = DeathmatchRules.FreeType;
        resurrection.Resurrect(inside, new GameActionPackets.ResurrectionRequest(1, ResurrectionType.Deathmatch));

        LastResult(inside).Result.Should().Be((ushort)ResultCode.Success);
        info.CharacterHp.Should().Be(1500);
        info.CharacterMp.Should().Be(700);
        A.CallTo(() => warp.Warp(inside, A<float>.That.Matches(x => x >= 203000 && x <= 207000),
            A<float>.That.Matches(y => y >= 83000 && y <= 87000), 0)).MustHaveHappenedOnceExactly();
        A.CallTo(() => casts.ApplyState(inside, DeathmatchRules.ProtectingStateId, 1, DeathmatchRules.ProtectingDurationTicks))
            .MustHaveHappenedOnceExactly();

        // Outside Deathmatch -> refused
        var outside = NewClient(2, "DeadInTown", TownX, TownY);
        StorageTestHarness.Session(outside).CharacterHp = 0;
        resurrection.Resurrect(outside, new GameActionPackets.ResurrectionRequest(2, ResurrectionType.Deathmatch));
        LastResult(outside).Result.Should().Be((ushort)ResultCode.NotActable);
    }

    // ---- D5: Restrictions (items 24/25, state bit 11, party, duel, recall, booth) ------------------------------

    [Test]
    public void Item_flags_24_and_25_gate_items_inside_and_outside_deathmatch()
    {
        var cantInDm = 1 << (int)ItemUseFlag.CantUseInDeathmatch;
        var onlyInDm = 1 << (int)ItemUseFlag.UsableInOnlyDeathmatch;

        ItemUseRules.CheckDeathmatch(cantInDm, inDeathmatch: true).Should().Be(ResultCode.NotActableInDeathmatch);
        ItemUseRules.CheckDeathmatch(cantInDm, inDeathmatch: false).Should().Be(ResultCode.Success);
        ItemUseRules.CheckDeathmatch(onlyInDm, inDeathmatch: false).Should().Be(ResultCode.ActableOnlyInDeathMatch);
        ItemUseRules.CheckDeathmatch(onlyInDm, inDeathmatch: true).Should().Be(ResultCode.Success);
        ItemUseRules.CheckDeathmatch(0, inDeathmatch: true).Should().Be(ResultCode.Success);
    }

    [Test]
    public void State_with_NotActableOnDeathmatch_is_refused_in_deathmatch()
    {
        var catalog = NewCatalog();
        var events = new DeathmatchEvents();
        _ = new DeathmatchService(catalog, A.Fake<IWarpService>(), A.Fake<ISkillCastService>(), A.Fake<IPartyService>(),
            A.Fake<IStatService>(), A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events);

        var buffCatalog = A.Fake<IBuffCatalog>();
        const ushort skillId = 51408;
        var fields = new CastableBuffFields(skillId, SkillCastKind.Buff, 314084, 0, Array.Empty<decimal>(),
            1000, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        A.CallTo(() => buffCatalog.TryGet(skillId, out fields)).Returns(true).AssignsOutAndRefParameters(fields);

        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.GetRule(314084)).Returns(new StateRule(314084, Array.Empty<int>(), 0, StateTimeType.NotActableOnDeathmatch, 0, Array.Empty<decimal>()));

        var casts = new SkillCastService(buffCatalog, A.Fake<IStatService>(), stateCatalog,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(),
            A.Fake<IWarpService>(), runTicks: false, deathmatch: events);

        var client = NewClient(1, "Angel", DmX, DmY);
        StorageTestHarness.Session(client).LearnedSkills[skillId] = 1;

        casts.Cast(client, new GameActionPackets.SkillRequest(skillId, 1, 1, DmX, DmY, 0, 0, 1));
        var skillFrame = SentOf(client).Single(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_SKILL);
        BinaryPrimitives.ReadUInt16LittleEndian(skillFrame.AsSpan(52, 2))
            .Should().Be((ushort)ResultCode.NotActableInDeathmatch);
    }

    [Test]
    public void Party_duel_recall_and_booth_are_refused_in_deathmatch()
    {
        var catalog = NewCatalog();
        var visibility = new PlayerVisibilityService(NullLogger<PlayerVisibilityService>.Instance);
        var partyService = new PartyService(visibility, A.Fake<IStatService>(), A.Fake<IBannedWordsRepository>(), deathmatch: catalog);
        var competeService = new CompeteService(visibility, runTicks: false, deathmatch: catalog);
        var recallService = new RecallFeatherService(partyService, visibility, deathmatch: catalog);

        var inDm = NewClient(1, "InDm", DmX, DmY, visibility: visibility);
        var inTown = NewClient(2, "InTown", TownX, TownY, visibility: visibility);
        visibility.EnterWorld(inDm);
        visibility.EnterWorld(inTown);

        // Party: create in DM -> ERROR_IN_DEATHMATCH
        partyService.TryHandleCommand(inDm, "/pcreate TestParty").Should().BeTrue();
        SentOf(inDm).Any(p => Encoding.UTF8.GetString(p).Contains("ERROR_IN_DEATHMATCH", StringComparison.Ordinal)).Should().BeTrue();

        // Party: invite target in DM -> ERROR_TARGET_IN_DEATHMATCH
        partyService.TryHandleCommand(inTown, "/pcreate TownParty");
        SentOf(inTown).Clear();
        partyService.TryHandleCommand(inTown, "/pinvite InDm");
        SentOf(inTown).Any(p => Encoding.UTF8.GetString(p).Contains("ERROR_TARGET_IN_DEATHMATCH", StringComparison.Ordinal)).Should().BeTrue();

        // Duel: from DM or targeting DM -> NotInCompetablePlace / TargetNotInCompeteablePlace
        SentOf(inDm).Clear();
        competeService.Request(inDm, new GameCompetePackets.CompeteRequest(0, "InTown"));
        LastResult(inDm).Result.Should().Be((ushort)ResultCode.NotInCompetablePlace);

        SentOf(inTown).Clear();
        competeService.Request(inTown, new GameCompetePackets.CompeteRequest(0, "InDm"));
        LastResult(inTown).Result.Should().Be((ushort)ResultCode.TargetNotInCompeteablePlace);

        // Recall feather: from DM -> NotActableInDeathmatch
        recallService.Check(inDm, 2, 1).Should().Be(ResultCode.NotActableInDeathmatch);

        // Recall feather: targeting a party member who moved into DM -> TargetInDeathmatch
        var member = NewClient(3, "Member", TownX, TownY, visibility: visibility);
        visibility.EnterWorld(member);
        SentOf(member).Clear();
        partyService.TryHandleCommand(inTown, "/pinvite Member");
        var inviteLine = SentOf(member).Select(p => Encoding.UTF8.GetString(p))
            .First(s => s.Contains("INVITE|", StringComparison.Ordinal));
        var parts = inviteLine.Substring(inviteLine.IndexOf("INVITE|", StringComparison.Ordinal)).TrimEnd('\0').Split('|');
        partyService.TryHandleCommand(member, $"/pjoin {parts[3]} {parts[4]}");
        StorageTestHarness.StandAt(member, DmX, DmY);
        recallService.Check(inTown, 3, 1).Should().Be(ResultCode.TargetInDeathmatch);
    }

    // ---- D6: Static healing prop 126001 / skill 64815 ----------------------------------------------------------

    [Test]
    public void Static_deathmatch_healing_prop_126001_heals_caster_only_and_enters_regen_cooldown()
    {
        var propInstance = new FieldPropInstance(5001, 126001, DmX, DmY, 0, 0, 0, 0, 1, 1, 1);
        var propRules = new PropRules(1, 3000, 0, Array.Empty<PropDrop>(), string.Empty);
        var propTemplate = new FieldPropTemplate(126001, DeathmatchRules.HealTreeSkill, 0, 1, 300, 15388, 0,
            new PropAction(PropActionKind.None, 0, 0, 0), Array.Empty<PropActivation>(), propRules);

        var propCatalog = A.Fake<IFieldPropCatalog>();
        A.CallTo(() => propCatalog.Instances).Returns(new[] { propInstance });
        A.CallTo(() => propCatalog.TryGetInstance(5001, out propInstance)).Returns(true).AssignsOutAndRefParameters(propInstance);
        A.CallTo(() => propCatalog.TryGetTemplate(126001, out propTemplate)).Returns(true).AssignsOutAndRefParameters(propTemplate);

        var propStates = new FieldPropStates(propCatalog);
        propStates.Tick(unchecked(ServerClock.Now + 3001u));
        var propUse = new FieldPropUse(propStates, propCatalog, A.Fake<ICharacterService>(), A.Fake<IFieldPropService>());
        var visibility = new PlayerVisibilityService(NullLogger<PlayerVisibilityService>.Instance);

        var vars = new decimal[20];
        vars[2] = 1m;   // var3 (1-based): 100% MaxHP
        vars[4] = 30m;  // var5 (1-based): 30m range
        vars[5] = 2m;   // var6 (1-based): OnlyAlly (caster only in Deathmatch)
        var skillFields = new CastableBuffFields(DeathmatchRules.HealTreeSkill, SkillCastKind.PropHeal, 0, 0, vars,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, EffectType: BuffCatalog.RegionHealByFieldProp);
        var buffCatalog = A.Fake<IBuffCatalog>();
        A.CallTo(() => buffCatalog.TryGet(DeathmatchRules.HealTreeSkill, out skillFields)).Returns(true).AssignsOutAndRefParameters(skillFields);

        var statService = A.Fake<IStatService>();
        A.CallTo(() => statService.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500 }, new StatBlock()));

        var casts = new SkillCastService(buffCatalog, statService, A.Fake<IStateCatalog>(),
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), propCatalog,
            A.Fake<IWarpService>(), players: visibility, runTicks: false, propUse: propUse);

        var caster = NewClient(1, "Caster", DmX, DmY, visibility: visibility);
        var enemy = NewClient(2, "Enemy", DmX + 10, DmY, visibility: visibility);
        visibility.EnterWorld(caster);
        visibility.EnterWorld(enemy);

        StorageTestHarness.Session(caster).CharacterHp = 200;
        StorageTestHarness.Session(enemy).CharacterHp = 200;
        const uint propHandle = 0x40000010u;
        lock (StorageTestHarness.Session(caster).PropVisibilityLock)
        {
            StorageTestHarness.Session(caster).SpawnedProps[5001] = propHandle;
            StorageTestHarness.Session(caster).SpawnedPropInstancesByHandle[propHandle] = 5001;
        }

        casts.Cast(caster, new GameActionPackets.SkillRequest(DeathmatchRules.HealTreeSkill, 1, propHandle, DmX, DmY, 0, 0, 1));

        StorageTestHarness.Session(caster).CharacterHp.Should().Be(1000, "prop 126001 heals the caster to full HP");
        StorageTestHarness.Session(enemy).CharacterHp.Should().Be(200, "OnlyAlly does not heal an opponent in Deathmatch");
        propStates.IsPresent(5001).Should().BeFalse("single-use prop disappears for its 30s regen time");

        // Second immediate cast is refused while the prop is regenerating.
        StorageTestHarness.Session(caster).CharacterHp = 500;
        casts.Cast(caster, new GameActionPackets.SkillRequest(DeathmatchRules.HealTreeSkill, 1, propHandle, DmX, DmY, 0, 0, 1));
        StorageTestHarness.Session(caster).CharacterHp.Should().Be(500);
    }

    [Test]
    public void Summon_states_are_stripped_on_deathmatch_enter_and_leave()
    {
        const int erasableState = 1001, keptState = 1002, quitState = 1003;
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.GetRule(erasableState))
            .Returns(new StateRule(erasableState, Array.Empty<int>(), 0, StateTimeType.EraseOnDead, 0, Array.Empty<decimal>()));
        A.CallTo(() => states.GetRule(keptState))
            .Returns(new StateRule(keptState, Array.Empty<int>(), 0, StateTimeType.NotErasableOnEnterDeathmatch, 0, Array.Empty<decimal>()));
        A.CallTo(() => states.GetRule(quitState))
            .Returns(new StateRule(quitState, Array.Empty<int>(), 0, StateTimeType.EraseOnQuitDeathmatch, 0, Array.Empty<decimal>()));
        A.CallTo(() => states.Resolve(A<int>._, A<int>._)).Returns(Array.Empty<StatEffect>());

        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 2000, MaxMp = 1000 }, new StatBlock()));

        var events = new DeathmatchEvents();
        var casts = new SkillCastService(A.Fake<IBuffCatalog>(), stats, states,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false, deathmatch: events);
        _ = new DeathmatchService(NewCatalog(), A.Fake<IWarpService>(), casts, A.Fake<IPartyService>(), stats,
            A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), events);

        var client = NewClient(1, "Summoner", TownX, TownY);
        var sent = SentOf(client);
        var info = StorageTestHarness.Session(client);
        var entry = new SummonWorldEntry
        {
            CardHandle = 100,
            Code = 2101,
            Name = "Pet",
            Level = 10,
            Hp = 500,
            MaxHp = 500,
            Mp = 300,
            MaxMp = 300,
            BaseStats = new StatBlock { MaxHp = 500, MaxMp = 300, MaxSp = 100 }
        };
        var summon = new SummonPresence(0x20000001u, entry, TownX, TownY, 0);
        summon.ActiveBuffs.Add(new ActiveBuff(1, erasableState, 0, 1, 0, uint.MaxValue));
        summon.ActiveBuffs.Add(new ActiveBuff(2, keptState, 0, 1, 0, uint.MaxValue));
        info.Summons = new[] { summon };

        // Enter Deathmatch: erasable summon buff disappears, NotErasableOnEnterDeathmatch stays.
        events.BeforeWarp(client, DmX, DmY);
        StorageTestHarness.StandAt(client, DmX, DmY);
        events.AfterWarp(client, wasInDeathmatch: false, DmX, DmY);

        summon.ActiveBuffs.Should().NotContain(b => b.StateId == erasableState);
        summon.ActiveBuffs.Should().Contain(b => b.StateId == keptState);
        sent.Any(frame =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == (ushort)GamePackets.TM_SC_STATE
            && BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7)) == summon.Handle
            && BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(13)) == (uint)erasableState).Should().BeTrue();

        // Leave Deathmatch: EraseOnQuitDeathmatch summon buff is stripped.
        summon.ActiveBuffs.Add(new ActiveBuff(3, quitState, 0, 1, 0, uint.MaxValue));
        sent.Clear();
        events.BeforeWarp(client, TownX, TownY);
        StorageTestHarness.StandAt(client, TownX, TownY);
        events.AfterWarp(client, wasInDeathmatch: true, TownX, TownY);

        summon.ActiveBuffs.Should().NotContain(b => b.StateId == quitState);
        summon.ActiveBuffs.Should().Contain(b => b.StateId == keptState);
        sent.Any(frame =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == (ushort)GamePackets.TM_SC_STATE
            && BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7)) == summon.Handle
            && BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(13)) == (uint)quitState).Should().BeTrue();
    }

    [Test]
    public void Huntaholic_entry_is_refused_from_deathmatch()
    {
        var dmEvents = new DeathmatchEvents();
        _ = new DeathmatchService(NewCatalog(), A.Fake<IWarpService>(), A.Fake<ISkillCastService>(),
            A.Fake<IPartyService>(), A.Fake<IStatService>(), A.Fake<ICharacterService>(),
            A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(), dmEvents);

        var huntCatalog = A.Fake<IHuntaholicCatalog>();
        var row = new HuntaholicRow { Id = HuntaholicRules.BearRoadId, LobbyX = 1800, LobbyY = 1800 };
        A.CallTo(() => huntCatalog.TryGet(HuntaholicRules.BearRoadId, out row))
            .Returns(true).AssignsOutAndRefParameters(row);

        var huntService = new HuntaholicService(huntCatalog, A.Fake<IPartyService>(), A.Fake<IWarpService>(),
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<IMonsterSpawnService>(), A.Fake<ISkillCastService>(), A.Fake<ICharacterService>(),
            A.Fake<IPlayerVisibilityService>(), runTicks: false, deathmatch: dmEvents);

        var client = NewClient(1, "Fighter", DmX, DmY);
        var sent = SentOf(client);

        huntService.InstanceGameEnter(client, 0);
        sent.Count(frame =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == (ushort)GamePackets.TM_SC_RESULT
            && BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(7)) == (ushort)GamePackets.TM_CS_INSTANCE_GAME_ENTER
            && BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9)) == (ushort)ResultCode.NotActableInDeathmatch).Should().Be(1);

        huntService.OnCheckInstanceSkill(client, HuntaholicService.WarpSkill)
            .Should().Be(ResultCode.NotActableInDeathmatch);
    }
}
