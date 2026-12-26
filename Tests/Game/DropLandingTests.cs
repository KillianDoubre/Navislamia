using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Navislamia.Configuration.Options;
using Navislamia.Game.Maps.Collision;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Rates;

namespace Tests.Game;

/// <summary><c>GameContent::GetValidRandomPos</c>: a monster's drop never lands where nobody can walk.</summary>
[TestFixture]
public class DropLandingTests
{
    private static List<(float X, float Y)> Land(float x, float y, params BlockPolygon[] obstacles)
    {
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        GameClient killer = StorageTestHarness.NewGameClient(connection);
        StorageTestHarness.Session(killer).CharacterHandle = 1;
        StorageTestHarness.StandAt(killer, 1000, 1000);
        var players = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        players.Registry.Register(1, killer);
        var ground = new GroundItemService(A.Fake<IMonsterDropCatalog>(), A.Fake<ICharacterService>(), A.Fake<IItemGroupCatalog>(),
            new RateService(new StaticOptionsMonitor<RatesOptions>(new RatesOptions { EventStatePath = "" })),
            players, collision: WorldCollision.From(new CollisionMap(obstacles)));
        for (var i = 0; i < 200; i++) ground.DropGoldForMonster(killer, 10, x, y, 0, 0, null, false);
        return connection.Sent.Where(frame => frame[4] == 3).Select(frame => (BitConverter.ToSingle(frame, 12), BitConverter.ToSingle(frame, 16))).ToList();
    }

    private static BlockPolygon Box(float left, float top, float right, float bottom) =>
        new([left, right, right, left], [top, top, bottom, bottom]);

    [Test]
    public void A_drop_falls_within_nine_units_of_the_corpse()
    {
        var drops = Land(1040, 1000);
        drops.Should().HaveCount(200).And.OnlyContain(p => Math.Abs(p.X - 1040) <= 9 && Math.Abs(p.Y - 1000) <= 9);
        drops.Distinct().Should().HaveCountGreaterThan(20);
    }

    [Test]
    public void A_drop_behind_an_obstacle_stays_on_the_corpse()
    {
        var drops = Land(1040, 1000, Box(1044, 900, 1100, 1100));
        drops.Should().HaveCount(200).And.OnlyContain(p => p.X < 1044);
        drops.Count(p => p == (1040, 1000)).Should().BeGreaterThan(20);
    }

    [Test]
    public void A_corpse_in_an_obstacle_drops_at_the_feet_of_the_killer() =>
        Land(1040, 1000, Box(1020, 900, 1100, 1100)).Should().HaveCount(200).And.OnlyContain(p => p.X == 1000 && p.Y == 1000);
}
