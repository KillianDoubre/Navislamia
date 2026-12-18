using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.Maps;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Services.Deathmatch;

public readonly record struct DeathmatchPoint(int X, int Y);

public sealed record DeathmatchZone(int Id, int Type, int MinLevel, int MaxLevel, DeathmatchPoint[] Spawns);

/// <summary>
/// The 8 <c>DeathmatchResource</c> arenas (7 ranked level tiers + 1 free zone) and geographic detection of
/// Deathmatch locations (<c>WorldLocation.LocationType == 11</c>, ids <c>120500–120504</c> and <c>120600–120604</c>).
/// </summary>
public interface IDeathmatchCatalog
{
    IReadOnlyList<DeathmatchZone> Zones { get; }

    /// <summary>Finds the arena for <paramref name="deathmatchType"/> (1 ranked, 2 free) and character level.</summary>
    bool TryGetZone(int deathmatchType, int level, out DeathmatchZone zone);

    /// <summary>Nearest arena by spawn coordinates (fallback when resurrecting without a cached type).</summary>
    bool TryGetNearestZone(float x, float y, out DeathmatchZone zone);

    /// <summary>Whether <paramref name="locationId"/> is a Deathmatch location (type 11).</summary>
    bool IsDeathmatchLocation(int locationId);

    /// <summary>Whether the point (<paramref name="x"/>, <paramref name="y"/>) lies in a Deathmatch location.</summary>
    bool IsInDeathmatch(float x, float y);
}

public sealed class DeathmatchCatalog : IDeathmatchCatalog
{
    private readonly DeathmatchZone[] _zones;
    private readonly IMapService _maps;
    private readonly IWorldLocationService _locations;
    private readonly Func<float, float, bool> _pointCheck;

    public DeathmatchCatalog(IMapService maps = null, IWorldLocationService locations = null)
        : this(LoadEmbedded(), maps, locations)
    {
    }

    public DeathmatchCatalog(IEnumerable<DeathmatchZone> zones, IMapService maps = null,
        IWorldLocationService locations = null, Func<float, float, bool> pointCheck = null)
    {
        _zones = (zones ?? Array.Empty<DeathmatchZone>()).ToArray();
        _maps = maps;
        _locations = locations;
        _pointCheck = pointCheck;
    }

    public IReadOnlyList<DeathmatchZone> Zones => _zones;

    public bool TryGetZone(int deathmatchType, int level, out DeathmatchZone zone)
    {
        foreach (var candidate in _zones)
        {
            if (candidate.Type == deathmatchType && level >= candidate.MinLevel && level <= candidate.MaxLevel
                && candidate.Spawns is { Length: > 0 })
            {
                zone = candidate;
                return true;
            }
        }

        zone = null;
        return false;
    }

    public bool TryGetNearestZone(float x, float y, out DeathmatchZone zone)
    {
        zone = null;
        var bestDistSq = double.MaxValue;
        foreach (var candidate in _zones)
        {
            if (candidate.Spawns is not { Length: > 0 }) continue;
            foreach (var spawn in candidate.Spawns)
            {
                var dx = x - spawn.X;
                var dy = y - spawn.Y;
                var distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    zone = candidate;
                }
            }
        }

        return zone is not null;
    }

    public bool IsDeathmatchLocation(int locationId) =>
        locationId != 0
        && _locations is not null
        && _locations.TryGet(locationId, out var location)
        && location.LocationType == DeathmatchRules.LocationType;

    public bool IsInDeathmatch(float x, float y)
    {
        if (_pointCheck is not null)
        {
            return _pointCheck(x, y);
        }

        if (_maps is null || _locations is null)
        {
            return false;
        }

        return IsDeathmatchLocation(_maps.GetLocationId(x, y));
    }

    public static DeathmatchZone[] LoadEmbedded()
    {
        using var stream = typeof(DeathmatchCatalog).Assembly
            .GetManifestResourceStream("Navislamia.DeathmatchResources.json")
            ?? throw new InvalidOperationException("The embedded deathmatch resource list is missing");
        return JsonSerializer.Deserialize<DeathmatchZone[]>(stream) ?? Array.Empty<DeathmatchZone>();
    }
}
