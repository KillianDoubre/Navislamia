using System;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Maps;
using Navislamia.Game.Scripting;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// The world's location and event area files, read from the client's extracted maps (DevConsole/Maps,
/// git-ignored: the test is inconclusive without them).
/// </summary>
[TestFixture]
public class MapLoadingTests
{
    private static string MapsDirectory()
    {
        for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent)
        {
            var maps = Path.Combine(dir.FullName, "DevConsole", "Maps");
            if (MapFiles.Index(maps).ContainsKey("TerrainSeamlessWorld.cfg")) return maps;
        }

        return null;
    }

    /// <summary>The even-odd rule read straight from its definition, against the server's tight loops, on the real obstacles.</summary>
    [Test]
    public void Obstacles_answer_like_the_plain_rule_on_the_real_maps()
    {
        var directory = MapsDirectory();
        if (directory is null) Assert.Inconclusive("DevConsole/Maps is not extracted");

        var map = Navislamia.Game.Maps.Collision.CollisionMap.Load(directory);
        var random = new Random(7);
        var (inside, blocked) = (0, 0);
        for (var i = 0; i < 40_000; i++)
        {
            var polygon = map.Polygons[random.Next(map.Polygons.Count)];
            float Near(float min, float max) => min - 60 + random.NextSingle() * (max - min + 120);
            var (ax, ay) = (Near(polygon.MinX, polygon.MaxX), Near(polygon.MinY, polygon.MaxY));
            var (bx, by) = (ax + random.NextSingle() * 400 - 200, ay + random.NextSingle() * 400 - 200);

            polygon.Contains(ax, ay).Should().Be(Plain(polygon, ax, ay));
            var walk = map.Near(Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by))
                .Exists(p => !Plain(p, ax, ay) && p.Blocks(ax, ay, bx, by));
            map.IsWalkBlocked(ax, ay, bx, by).Should().Be(walk);
            if (Plain(polygon, ax, ay)) inside++;
            if (walk) blocked++;
        }

        inside.Should().BeGreaterThan(1000, "the sample must exercise both answers");
        blocked.Should().BeInRange(1000, 39_000);

        static bool Plain(Navislamia.Game.Maps.Collision.BlockPolygon p, float x, float y)
        {
            if (x < p.MinX || x > p.MaxX || y < p.MinY || y > p.MaxY) return false;
            var answer = false;
            for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
                if (p.Ys[i] > y != p.Ys[j] > y
                    && x < (p.Xs[j] - p.Xs[i]) * (y - p.Ys[i]) / (p.Ys[j] - p.Ys[i]) + p.Xs[i]) answer = !answer;
            return answer;
        }
    }

    [Test]
    public void The_maps_load_quickly_and_place_hidden_village_in_its_location()
    {
        var directory = MapsDirectory();
        if (directory is null) Assert.Inconclusive("DevConsole/Maps is not extracted on this machine");

        var service = new MapService(NullLogger<MapService>.Instance, new ScriptService(NullLogger<ScriptService>.Instance));
        var started = Stopwatch.GetTimestamp();
        service.Start(directory);
        var elapsed = Stopwatch.GetElapsedTime(started);

        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        // Yurie, the Hidden Village teleporter (222198, 20274): WorldLocation 130101, the village itself (string
        // 70130101 "Hidden Village", inside the 130100 tile area of the same name).
        service.GetLocationId(222198, 20274).Should().Be(130101);
        service.GetEventAreas().Should().NotBeEmpty();
    }

    /// <summary>
    /// The extracted files are lower case, the code and the <c>.cfg</c> are not: a Linux server found no location at
    /// all. The index gives the file's own name, the only one Linux opens.
    /// </summary>
    [Test]
    public void The_map_files_are_found_whatever_the_case_of_their_names()
    {
        var directory = Directory.CreateTempSubdirectory("navislamia-maps").FullName;
        try
        {
            var config = Path.Combine(directory, "terrainseamlessworld.cfg");
            var map = Path.Combine(directory, "m000_000.nfc");
            File.WriteAllText(config, "");
            File.WriteAllText(map, "");

            var files = MapFiles.Index(directory);

            files["TerrainSeamlessWorld.cfg"].Should().Be(config);
            files["M000_000.nfc"].Should().Be(map);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        MapFiles.Index(directory).Should().BeEmpty("a server without the maps still starts");
    }
}
