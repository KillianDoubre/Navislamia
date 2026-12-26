using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>Who sees a monster come back, and what a synchronization drawn before a teleport may do to the view.</summary>
[TestFixture]
public class MonsterRespawnViewTests
{
    private PlayerRegistry _registry;
    private MonsterWorldState _world;
    private MonsterSpawnService _spawns;
    private CombatService _combat;

    [SetUp]
    public void SetUp()
    {
        _registry = new PlayerRegistry();
        var repository = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => repository.GetAll())
            .Returns(new[] { new MonsterResourceEntity { Id = 2101, Level = 1, Hp = 980 } });
        _world = new MonsterWorldState(repository, Options.Create(new MonsterSpawnOptions
        {
            Spawns =
            {
                new MonsterSpawnPoint { MonsterId = 2101, X = 1000, Y = 1000, Count = 1 },
                new MonsterSpawnPoint { MonsterId = 2101, X = 9000, Y = 9000, Count = 1 },
            }
        }));
        _spawns = new MonsterSpawnService(_world);
        var players = A.Fake<IPlayerVisibilityService>();
        A.CallTo(() => players.Registry).Returns(_registry);
        _combat = new CombatService(_world, _spawns, A.Fake<ILevelingService>(), A.Fake<IGroundItemService>(),
            A.Fake<Navislamia.Game.Services.Rates.IRateService>(), A.Fake<IStatService>(), A.Fake<IStateCatalog>(),
            A.Fake<Navislamia.Game.Services.Party.IPartyService>(), players: players, runTicks: false);
    }

    [Test]
    public void A_monster_that_comes_back_is_shown_to_everybody_near_it_and_to_nobody_else()
    {
        var near = Player(1, 1100, 1000);
        var away = Player(2, 1000 + WorldVisibility.ViewRange + 1, 1000);
        var otherLayer = Player(3, 1100, 1000, layer: 1);
        _world.Kill(0, DateTime.UtcNow);

        _combat.ProcessRespawns(DateTime.UtcNow.AddSeconds(1));

        StorageTestHarness.Session(near).SpawnedMonsters.Keys.Should().Equal(0);
        StorageTestHarness.Session(away).SpawnedMonsters.Should().BeEmpty();
        StorageTestHarness.Session(otherLayer).SpawnedMonsters.Should().BeEmpty();
    }

    [Test]
    public void A_synchronization_that_waited_for_a_teleport_shows_the_new_place()
    {
        var client = Player(1, 1000, 1000);
        var info = StorageTestHarness.Session(client);
        using var started = new ManualResetEventSlim();
        Task late;
        lock (info.MonsterVisibilityLock)
        {
            late = Task.Factory.StartNew(() => { started.Set(); _spawns.Sync(client); }, TaskCreationOptions.LongRunning);
            started.Wait();
            // Long enough for it to reach the lock held here.
            Thread.Sleep(100);
            (info.X, info.Y) = (9000, 9000);
        }

        late.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        info.SpawnedMonsters.Keys.Should().Equal(1);
    }

    private GameClient Player(uint handle, float x, float y, byte layer = 0)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.X, info.Y, info.Layer) = (handle, x, y, layer);
        _registry.Register(handle, client);
        return client;
    }
}
