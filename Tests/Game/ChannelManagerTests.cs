using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Channels;
using Navislamia.Game.Services.Deathmatch;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Pets;

namespace Tests.Game;

[TestFixture]
public class ChannelManagerTests
{
    private const float TraineeX = 170000f;
    private const float TraineeY = 48000f;
    private const float TownX = 116542f;
    private const float TownY = 58190f;
    private const float DmX = 204129f; // inside 120504 (201600..209664, 80640..88704)
    private const float DmY = 86584f;

    private static GameClient NewClient(uint handle, float x = TownX, float y = TownY, byte layer = 0)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = handle;
        info.CharacterName = $"Player{handle}";
        info.CharacterLevel = 100;
        info.CharacterHp = 1000;
        info.CharacterMaxHp = 1000;
        info.CharacterMp = 500;
        info.X = info.DestinationX = x;
        info.Y = info.DestinationY = y;
        info.Layer = layer;
        return client;
    }

    [Test]
    public void The_channels_a_menu_offers_are_numbered_from_1_and_only_exist_where_users_are_limited()
    {
        var manager = new ChannelManager();
        var limited = manager.Channels.First(channel => channel.Type == ChannelType.UserLimit);
        manager.GetMaxChannelNumber(limited.Id).Should().Be(limited.MaxChannelNum);
        manager.GetLayerOfChannel(limited.Id, 1).Should().Be(0, "the first channel is the area's own layer");
        manager.GetLayerOfChannel(limited.Id, 2).Should().Be(1);
        foreach (var number in new[] { -1, 0, limited.MaxChannelNum + 1, int.MaxValue })
            manager.GetLayerOfChannel(limited.Id, number).Should().Be(0, "there is no channel {0}", number);
        manager.GetMaxChannelNumber(-1).Should().Be(1);
        manager.GetLayerOfChannel(-1, 2).Should().Be(0);
    }

    [Test]
    public void Embedded_catalog_loads_all_31_official_channels_and_resolves_areas()
    {
        var manager = new ChannelManager();
        manager.Channels.Should().HaveCount(31);
        manager.Channels.Count(c => c.Type == ChannelType.UserLimit).Should().Be(15);
        manager.Channels.Count(c => c.Type == ChannelType.Dungeon).Should().Be(16);

        manager.GetChannelId(TraineeX, TraineeY).Should().Be(1000);
        var trainee = manager.Channels.Single(c => c.Id == 1000);
        trainee.ProperUser.Should().Be(100);
        trainee.MaxChannelNum.Should().Be(10);

        manager.GetChannelId(DmX, DmY).Should().Be(120504);
        var dm = manager.Channels.Single(c => c.Id == 120504);
        dm.ProperUser.Should().Be(64);
        dm.MaxChannelNum.Should().Be(2);

        // Inverted Y rectangle (top 32172 > bottom 21982) for channel 120100 still matches.
        manager.GetChannelId(200000f, 27000f).Should().Be(120100);

        // Open world returns 0.
        manager.GetChannelId(TownX, TownY).Should().Be(0);
        manager.GetProperLayer(TownX, TownY).Should().Be(0);
    }

    [Test]
    public void Overflow_assigns_next_layer_balances_when_all_full_and_releases_on_leave()
    {
        var def = new ChannelDefinition(1000, 161280, 32256, 193536, 64512, ChannelType.UserLimit, ProperUser: 2, MaxChannelNum: 3);
        var manager = new ChannelManager(new[] { def });

        var p1 = NewClient(1);
        var p2 = NewClient(2);
        var p3 = NewClient(3);
        var p4 = NewClient(4);
        var p5 = NewClient(5);
        var p6 = NewClient(6);
        var p7 = NewClient(7);

        // First two go to layer 0.
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(0);
        manager.Enter(p1, TraineeX, TraineeY, 0);
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(0);
        manager.Enter(p2, TraineeX, TraineeY, 0);

        // Layer 0 is now at ProperUser (2): overflow to layer 1.
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(1);
        manager.Enter(p3, TraineeX, TraineeY, 1);
        manager.Enter(p4, TraineeX, TraineeY, 1);

        // Layer 1 is full too: overflow to layer 2.
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(2);
        manager.Enter(p5, TraineeX, TraineeY, 2);
        manager.Enter(p6, TraineeX, TraineeY, 2);

        // All 3 layers are at 2: balances to lowest layer (0), then layer 1.
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(0);
        manager.Enter(p7, TraineeX, TraineeY, 0);
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(1);

        // When p1 and p7 leave layer 0 (count drops to 1 < 2), layer 0 becomes available again.
        manager.Leave(p1);
        manager.Leave(p7);
        manager.GetPlayerCount(1000, 0).Should().Be(1);
        manager.GetProperLayer(TraineeX, TraineeY).Should().Be(0);
    }

    [Test]
    public void Overflow_layer_clones_and_cleans_up_monsters_inside_the_channel_area()
    {
        var monsterRepo = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => monsterRepo.GetAll()).Returns(new MonsterResourceEntity[]
        {
            new() { Id = 101, Level = 5, Hp = 500, Mp = 100, Race = 1, Size = 10, Scale = 1 },
            new() { Id = 102, Level = 10, Hp = 800, Mp = 100, Race = 1, Size = 10, Scale = 1 }
        });

        var options = Options.Create(new MonsterSpawnOptions
        {
            Spawns =
            {
                new MonsterSpawnPoint { MonsterId = 101, X = (int)TraineeX, Y = (int)TraineeY, Count = 2, Radius = 0, Layer = 0 },
                new MonsterSpawnPoint { MonsterId = 102, X = (int)TownX, Y = (int)TownY, Count = 1, Radius = 0, Layer = 0 }
            }
        });
        var worldState = new MonsterWorldState(monsterRepo, options);
        var def = new ChannelDefinition(1000, 161280, 32256, 193536, 64512, ChannelType.UserLimit, ProperUser: 1, MaxChannelNum: 3);
        var manager = new ChannelManager(new[] { def }, worldState);

        var p1 = NewClient(1);
        var p2 = NewClient(2);
        manager.Enter(p1, TraineeX, TraineeY, 0);

        // Layer 1 has no monsters yet.
        worldState.WithinRange(TraineeX, TraineeY, 500f).Where(m => m.Layer == 1).Should().BeEmpty();

        // Entering overflow layer 1 clones the 2 Trainee Island monsters (and NOT the town monster).
        manager.Enter(p2, TraineeX, TraineeY, 1);
        worldState.WithinRange(TraineeX, TraineeY, 500f).Count(m => m.Layer == 1).Should().Be(2);
        worldState.WithinRange(TownX, TownY, 500f).Where(m => m.Layer == 1).Should().BeEmpty();

        // Leaving layer 1 removes the cloned layer-1 monsters while keeping layer-0 intact.
        manager.Leave(p2);
        worldState.WithinRange(TraineeX, TraineeY, 500f).Where(m => m.Layer == 1).Should().BeEmpty();
        worldState.WithinRange(TraineeX, TraineeY, 500f).Count(m => m.Layer == 0).Should().Be(2);
    }

    [Test]
    public void WarpService_assigns_overflow_layer_on_entry_and_resets_to_zero_on_exit()
    {
        var def = new ChannelDefinition(1000, 161280, 32256, 193536, 64512, ChannelType.UserLimit, ProperUser: 1, MaxChannelNum: 2);
        var manager = new ChannelManager(new[] { def });
        var warp = new WarpService(
            A.Fake<INpcSpawnService>(), A.Fake<IMonsterSpawnService>(), A.Fake<IFieldPropService>(),
            A.Fake<ICombatService>(), A.Fake<IPetSummonService>(), A.Fake<IPlayerVisibilityService>(),
            A.Fake<IGroundItemService>(), channels: manager);

        var p1 = NewClient(1);
        var p2 = NewClient(2);

        warp.Warp(p1, TraineeX, TraineeY);
        StorageTestHarness.Session(p1).Layer.Should().Be(0);
        manager.GetPlayerCount(1000, 0).Should().Be(1);

        warp.Warp(p2, TraineeX, TraineeY);
        StorageTestHarness.Session(p2).Layer.Should().Be(1, "layer 0 reached ProperUser=1 so p2 overflows to layer 1");
        manager.GetPlayerCount(1000, 1).Should().Be(1);

        // Warping p2 back to open world resets layer to 0 and releases channel 1000 layer 1.
        warp.Warp(p2, TownX, TownY);
        StorageTestHarness.Session(p2).Layer.Should().Be(0);
        manager.GetPlayerCount(1000, 1).Should().Be(0);
    }

    [Test]
    public void DeathmatchService_uses_ChannelManager_overflow_layer_when_arena_layer_0_is_full()
    {
        var channelsWithCap1 = ChannelManager.LoadEmbedded()
            .Select(c => c.Type == ChannelType.UserLimit ? c with { ProperUser = 1 } : c).ToArray();
        var manager = new ChannelManager(channelsWithCap1);
        var warp = A.Fake<IWarpService>();
        var catalog = new DeathmatchCatalog(DeathmatchCatalog.LoadEmbedded(),
            pointCheck: (x, y) => x >= 195000f && x <= 210000f && y >= 80000f && y <= 115000f);
        var service = new DeathmatchService(catalog, warp, A.Fake<ISkillCastService>(), A.Fake<Navislamia.Game.Services.Party.IPartyService>(),
            A.Fake<IStatService>(), A.Fake<ICharacterService>(), A.Fake<IItemUseCatalog>(), A.Fake<IPlayerVisibilityService>(),
            channels: manager);

        var zone = catalog.Zones.First(z => z.Type == DeathmatchRules.FreeType);
        var sampleSpawn = zone.Spawns[0];
        manager.GetChannelId(sampleSpawn.X, sampleSpawn.Y).Should().NotBe(0);
        var occupant = NewClient(1, sampleSpawn.X, sampleSpawn.Y, layer: 0);
        manager.Enter(occupant, sampleSpawn.X, sampleSpawn.Y, 0);

        var newcomer = NewClient(2, TownX, TownY, layer: 0);

        service.OnFireInstanceSkill(newcomer, DeathmatchRules.FreeWarpSkill).Should().Be(Navislamia.Game.Network.Packets.ResultCode.Success);
        A.CallTo(() => warp.Warp(newcomer, A<float>._, A<float>._, (byte)1)).MustHaveHappenedOnceExactly();
    }
}
