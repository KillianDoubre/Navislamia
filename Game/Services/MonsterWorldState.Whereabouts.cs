using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>What the state keeps so that no question about a few monsters looks at all of them, nor at the database.</summary>
public partial class MonsterWorldState
{
    /// <summary>Everybody who walked, and every monster added while the server runs. The state lock covers it.</summary>
    private readonly WhereaboutsIndex _whereabouts = new(WorldVisibility.ViewRange);

    /// <summary>Every kind of monster, read once: a script that calls reinforcements must not wait for the database.</summary>
    private Dictionary<int, MonsterResourceEntity> _resources;
    private Dictionary<int, StatBaseStats> _baseStats;

    // The only writers of _movement and _scriptSpawns: the index must follow both. The state lock is held.

    private void SetMovement(long id, Movement move)
    {
        _movement[id] = move;
        var (minX, maxX) = (Math.Min(move.StartX, move.DestX), Math.Max(move.StartX, move.DestX));
        var (minY, maxY) = (Math.Min(move.StartY, move.DestY), Math.Max(move.StartY, move.DestY));
        foreach (var (x, y) in move.Path ?? Array.Empty<(float X, float Y)>())
        {
            (minX, maxX) = (Math.Min(minX, x), Math.Max(maxX, x));
            (minY, maxY) = (Math.Min(minY, y), Math.Max(maxY, y));
        }

        _whereabouts.Set(id, minX, minY, maxX, maxY);
    }

    private void EndMovement(long id)
    {
        _movement.Remove(id);
        if (_scriptSpawns.TryGetValue(id, out var spawn)) _whereabouts.Set(id, spawn.X, spawn.Y, spawn.X, spawn.Y);
        else _whereabouts.Remove(id);
    }

    private void AddScriptSpawn(MonsterInstance monster)
    {
        _scriptSpawns.Add(monster.InstanceId, monster);
        _whereabouts.Set(monster.InstanceId, monster.X, monster.Y, monster.X, monster.Y);
    }

    /// <summary>One instance of each point, built from what is in memory. <see cref="_loadLock"/> is held.</summary>
    private IReadOnlyList<MonsterInstance> BuildFrom(IReadOnlyCollection<MonsterSpawnPoint> points, Func<float, float, bool> isBlocked = null)
    {
        var resources = Resources(points.Select(point => point.ResourceId ?? point.MonsterId).ToHashSet());
        return MonsterInstanceFactory.Build(points, resources, BaseStats, isBlocked: isBlocked,
            useSecondaryRewards: _options.UseSecondaryRewards);
    }

    /// <summary>The rows of these monsters, out of the whole table read the first time. <see cref="_loadLock"/> is held.</summary>
    private IReadOnlyList<MonsterResourceEntity> Resources(IReadOnlySet<int> ids)
    {
        if (_resources is null)
        {
            var all = _repository.GetAll();
            _baseStats = LoadBaseStats(all);
            _resources = all.ToDictionary(resource => (int)resource.Id);
        }

        var found = new List<MonsterResourceEntity>(ids.Count);
        foreach (var id in ids)
            if (_resources.TryGetValue(id, out var resource)) found.Add(resource);
        return found;
    }

    private StatBaseStats? BaseStats(int id) => _baseStats.TryGetValue(id, out var stats) ? stats : null;
}
