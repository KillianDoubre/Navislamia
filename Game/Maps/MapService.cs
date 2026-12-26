using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;
using Navislamia.Game.Scripting;

namespace Navislamia.Game.Maps;

/// <summary>
/// The places of the world: the locations (<c>.nfc</c>) and the event areas (<c>.nfe</c>) of the client's map files.
/// The blocking polygons (<c>.nfa</c>) are <c>WorldCollision</c>'s, and the scripts of a map (<c>.nfs</c>) are not read:
/// the monsters and the props they name come from their own catalogues.
/// </summary>
public class MapService(ILogger<MapService> logger, IScriptService scripts) : IMapService
{
    private readonly record struct Location(int Id, int Priority, float Size);

    /// <summary>What a load produces, published at once: a reader sees the world before it or after it.</summary>
    private sealed class World(List<(Location, PolygonF)> locations, List<EventAreaInfo> eventAreas)
    {
        public readonly PolygonGrid<Location> Locations = new(locations);
        public readonly EventAreaInfo[] EventAreas = [.. eventAreas];
        public readonly ILookup<int, EventAreaInfo> EventAreasById = eventAreas.ToLookup(area => area.Id);
    }

    /// <summary>
    /// The last places looked up, by position: one spell cast in a crowd asks several times where each of its targets
    /// stands, and most of them have not moved since. An answer only holds for the world it was searched in.
    /// </summary>
    private sealed record KnownPlace(float X, float Y, int LocationId, World World);

    private const int KnownPlaceCount = 4096;
    private const int WholeTilePriority = 0x7ffffffe;

    private readonly KnownPlace[] _knownPlaces = new KnownPlace[KnownPlaceCount];
    private World _world = new([], []);

    /// <summary>Set by <c>call_lc_In(id)</c>, the only line of a location's script.</summary>
    [ThreadStatic] private static int _currentLocationId;

    public static void SetCurrentLocationId(int id) => _currentLocationId = id;

    public EventAreaInfo[] GetEventAreas() => Volatile.Read(ref _world).EventAreas;

    public bool TryGetEventArea(int eventAreaId, int areaIndex, out EventAreaInfo eventArea)
    {
        eventArea = areaIndex < 0
            ? null
            : Volatile.Read(ref _world).EventAreasById[eventAreaId].ElementAtOrDefault(areaIndex);
        return eventArea is not null;
    }

    public int GetLocationId(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return 0;

        var world = Volatile.Read(ref _world);
        ref var known = ref _knownPlaces[HashCode.Combine(x, y) & (KnownPlaceCount - 1)];
        if (Volatile.Read(ref known) is { } place && place.X == x && place.Y == y && place.World == world)
        {
            return place.LocationId;
        }

        // The lowest priority wins; between two equal ones, the smaller place, which lies inside the other.
        var found = new Location(0, int.MaxValue, 0);
        foreach (var location in world.Locations.At(x, y))
        {
            if (location.Priority < found.Priority || location.Priority == found.Priority && location.Size < found.Size)
            {
                found = location;
            }
        }

        Volatile.Write(ref known, new KnownPlace(x, y, found.Id, world));
        return found.Id;
    }

    public void Start(string directory)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var files = MapFiles.Index(directory);
            if (SeamlessWorld.Load(files) is not { } layout)
            {
                logger.LogWarning("No map in {directory}: no locations and no event areas", directory);
                return;
            }

            var locations = new List<(Location, PolygonF)>();
            var eventAreas = new List<EventAreaInfo>();
            foreach (var tile in layout.Tiles)
            {
                if (tile.WorldId != -1) locations.Add(Place(tile.WorldId, WholeTilePriority, WholeTile(layout, tile)));
                if (files.TryGetValue(tile.Name + ".nfc", out var file)) ReadLocations(file, layout, tile, locations);
                if (files.TryGetValue(tile.Name + ".nfe", out file)) ReadEventAreas(file, layout, tile, eventAreas);
            }

            Volatile.Write(ref _world, new World(locations, eventAreas));
            logger.LogInformation("Loaded {maps} maps ({locations} places, {areas} event areas) in {ms} ms",
                layout.Tiles.Count, locations.Count, eventAreas.Count,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the maps");
        }
    }

    private static (Location, PolygonF) Place(int id, int priority, PolygonF area) =>
        (new Location(id, priority, (area.Right - area.Left) * (area.Bottom - area.Top)), area);

    private static PolygonF WholeTile(SeamlessWorld layout, SeamlessWorld.Tile tile)
    {
        var length = layout.MapLength;
        var (left, top, right, bottom) = (tile.X * length, tile.Y * length, (tile.X + 1) * length, (tile.Y + 1) * length);
        return new PolygonF([new(left, top), new(right, top), new(right, bottom), new(left, bottom)]);
    }

    private static void ReadEventAreas(string file, SeamlessWorld layout, SeamlessWorld.Tile tile, List<EventAreaInfo> areas)
    {
        using var reader = new BinaryReader(new MemoryStream(File.ReadAllBytes(file)));
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var id = reader.ReadInt32();
            for (var polygons = reader.ReadInt32(); polygons > 0; polygons--)
            {
                areas.Add(new EventAreaInfo(id, ReadPoints(reader, layout, tile)));
            }
        }
    }

    private void ReadLocations(string file, SeamlessWorld layout, SeamlessWorld.Tile tile, List<(Location, PolygonF)> locations)
    {
        using var reader = new BinaryReader(new MemoryStream(File.ReadAllBytes(file)));
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var priority = reader.ReadInt32();
            reader.ReadBytes(4 * sizeof(float)); // its centre and its radius
            reader.ReadBytes(reader.ReadInt32()); // its name
            var script = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())).Trim('\0');

            _currentLocationId = 0;
            if (script.Length > 0) scripts.RunString(script);
            var id = _currentLocationId;

            for (var polygons = reader.ReadInt32(); polygons > 0; polygons--)
            {
                var points = ReadPoints(reader, layout, tile);
                if (id != 0) locations.Add(Place(id, priority, new PolygonF(points)));
            }
        }
    }

    private static PointF[] ReadPoints(BinaryReader reader, SeamlessWorld layout, SeamlessWorld.Tile tile)
    {
        var points = new PointF[reader.ReadInt32()];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = new PointF(layout.MapLength * tile.X + reader.ReadInt32() * layout.AttributeLength,
                layout.MapLength * tile.Y + reader.ReadInt32() * layout.AttributeLength);
        }

        return points;
    }
}
