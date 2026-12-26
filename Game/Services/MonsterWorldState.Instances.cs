using System.Collections.Generic;
using Navislamia.Configuration.Options;

namespace Navislamia.Game.Services;

/// <summary>
/// Monsters a game instance owns (the HuntaHolic hunt): spawned on the instance's layer at a position its caller
/// drew, kept in the same sparse script-spawn table as Lua reinforcements, and removed by the instance when the hunt
/// ends (<c>clearMonsters</c>). A dead one is removed by the ordinary respawn sweep, which never brings a script
/// spawn back: the instance schedules its own respawn.
/// </summary>
public partial class MonsterWorldState
{
    private readonly HashSet<long> _standing = new();

    /// <summary>Built once per resource: a hunt places a thousand monsters of a dozen kinds at once.</summary>
    private readonly Dictionary<int, MonsterInstance> _instanceTemplates = new();

    /// <summary><c>GameContent::IsBlocked</c>: a spawn point inside an obstacle is drawn again.</summary>
    public bool IsBlockedPoint(float x, float y) => !_collision.IsEmpty && _collision.IsBlocked(x, y);

    /// <summary>
    /// <c>respawnMonster(x, y, layer, monster_id, is_wandering, …)</c>: one instance of the resource, or null when the
    /// resource is unknown.
    /// </summary>
    public MonsterInstance? SpawnInstanceMonster(int monsterId, float x, float y, byte layer, bool wandering)
    {
        lock (_loadLock)
        {
            if (!_instanceTemplates.TryGetValue(monsterId, out var template))
            {
                var templates = BuildFrom(new[] { new MonsterSpawnPoint { MonsterId = monsterId, Count = 1 } });
                if (templates.Count == 0) return null;
                _instanceTemplates[monsterId] = template = templates[0];
            }

            lock (_stateLock)
            {
                var instance = template with { InstanceId = _nextInstanceId++, X = x, Y = y, Layer = layer };
                AddScriptSpawn(instance);
                if (!wandering) _standing.Add(instance.InstanceId);
                return instance;
            }
        }
    }

    /// <summary><c>clearMonsters</c>: the instance's monsters leave the world, dead or alive.</summary>
    public void RemoveInstanceMonsters(IEnumerable<long> ids)
    {
        lock (_stateLock)
        {
            foreach (var id in ids)
            {
                if (_scriptSpawns.ContainsKey(id)) Forget(id);
            }
        }
    }
}
