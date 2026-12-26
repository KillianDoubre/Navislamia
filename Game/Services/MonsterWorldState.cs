using System;
using System.Linq;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.Maps.Collision;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Services.MonsterSkills;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// A move the server started: the destination, the speed byte, and the server tick it began at. The
/// caller broadcasts <c>TS_SC_MOVE</c> with this start tick and speed
/// so every client interpolates the same path the server does.
/// </summary>
/// <remarks>
/// <see cref="Path"/> holds every waypoint (the destination last) when the move goes around an obstacle;
/// null for a straight move.
/// </remarks>
public readonly record struct MoveOrder(float DestX, float DestY, byte Speed, uint StartTick,
    IReadOnlyList<(float X, float Y)> Path = null);

public partial class MonsterWorldState
{
    private readonly ILogger _logger = Log.ForContext<MonsterWorldState>();
    private readonly IMonsterResourceRepository _repository;
    private readonly IStatResourceRepository _statResources;
    private readonly CollisionMap _collision;
    private readonly MonsterSpawnOptions _options;
    private const float WanderRadiusMin = 75f;
    private const float WanderRadiusMax = 150f;
    // Wait long enough after a monster enters view for the client's async .cob loader to finish before the first
    // wander TS_SC_MOVE arrives; otherwise NPlayAnimation drops ANI_WALK/ANI_RUN and the monster slides in idle pose.
    private const int FirstMoveMinMs = 2500;
    private const int FirstMoveMaxMs = 6000;
    private const int MoveIntervalMinMs = 6000;
    private const int MoveIntervalMaxMs = 12000;

    private readonly System.Threading.Lock _loadLock = new();
    private readonly System.Threading.Lock _stateLock = new();

    private readonly Dictionary<long, int> _currentHp = new();
    private readonly Dictionary<long, int> _currentMp = new();
    private readonly Dictionary<long, DateTime> _respawnAt = new();
    private readonly Dictionary<long, int> _dungeonRegen = new();

    // A monster's active move, interpolated over time exactly as the client does, so the server's
    // notion of where a monster is matches the animation the client is playing. Replaces the old
    // snap-to-destination, which jumped the server position ahead of the walk and read as jitter.
    private readonly Dictionary<long, Movement> _movement = new();
    private readonly Dictionary<long, DateTime> _nextMoveAt = new();

    // Monsters walking home after dropping aggro: idle wander must leave them alone until they arrive,
    // otherwise a fresh wander destination hijacks the return the moment the target is dropped.
    private readonly HashSet<long> _returningHome = new();
    private readonly HashSet<long> _invincibleReturns = new();
    // StructCreature::SetMovableTime: holds chase moves while a monster's attack animation is still locked on the client.
    private readonly Dictionary<long, uint> _movableAt = new();

    // Sparse like every other map here: almost no monster ever carries a state.
    private readonly Dictionary<long, List<ActiveBuff>> _states = new();
    private static readonly IReadOnlyList<ActiveBuff> EmptyStates = Array.Empty<ActiveBuff>();
    private ushort _nextStateHandle;

    // A monster's skill cooldowns (skill id -> ready tick), sparse: only a monster that cast carries any.
    private readonly Dictionary<long, Dictionary<int, uint>> _skillReady = new();
    private readonly Dictionary<long, uint> _skillOpportunity = new();
    private readonly Dictionary<long, uint> _combatStarted = new();
    private readonly Dictionary<long, uint[]> _triggerFlags = new();
    private readonly Dictionary<long, int> _lifeVersions = new();

    public int LifeVersion(long instanceId)
    { lock (_stateLock) return _lifeVersions.GetValueOrDefault(instanceId); }

    public bool CheckTrigger(long instanceId, IReadOnlyList<MonsterTriggerOptions> triggers,
        int index, uint now, ICombatRandom random)
    {
        lock (_stateLock)
        {
            if (!_triggerFlags.TryGetValue(instanceId, out var flags) || flags.Length != triggers.Count)
            {
                flags = new uint[triggers.Count];
                for (var i = 0; i < flags.Length; i++)
                    if (triggers[i].Type is 3 or 4) flags[i] = Math.Max(1u, _combatStarted.GetValueOrDefault(instanceId, now));
                _triggerFlags[instanceId] = flags;
            }
            var hpPercentage = (int)((long)GetHp(instanceId) * 100 / Math.Max(1, MaxHp(instanceId)));
            return MonsterTriggerRules.Check(triggers[index], hpPercentage, now, ref flags[index], random);
        }
    }

    public bool TrySkillOpportunity(long instanceId, uint now, uint interval)
    {
        lock (_stateLock)
        {
            if (_skillOpportunity.TryGetValue(instanceId, out var ready) && unchecked((int)(now - ready)) < 0) return false;
            _skillOpportunity[instanceId] = unchecked(now + Math.Max(1u, interval));
            return true;
        }
    }

    public bool HasLineOfSight(float x, float y, float targetX, float targetY) =>
        _collision.IsEmpty || !_collision.IsWalkBlocked(x, y, targetX, targetY);

    // A monster's single aggro target, sparse like the rest: only a monster in combat carries one.
    private readonly Dictionary<long, AggroTarget> _aggro = new();

    /// <summary>
    /// Every player a monster hates, with how much (<c>StructMonster</c>'s <c>_HATE_TAG</c> list), and the hate
    /// its current target held when it became or last stayed the target (<c>+0x2414</c>).
    /// </summary>
    private readonly Dictionary<long, Dictionary<GameClient, Hatred>> _hate = new();
    private readonly Dictionary<long, int> _targetHate = new();

    /// <summary>
    /// The part of a master's hate a monster owes to the master's summon (<c>StructMonster::addHate</c> on the
    /// summon): the hate list stays keyed by the player, and this says which summon earned how much of it.
    /// </summary>
    private readonly Dictionary<long, Dictionary<GameClient, (uint Handle, int Hate)>> _summonHate = new();

    private SpatialIndex<MonsterInstance> _index;
    private Dictionary<long, MonsterInstance> _byId;
    private readonly Dictionary<long, MonsterInstance> _scriptSpawns = new();
    private readonly Dictionary<(int ChannelId, byte Layer), long[]> _channelLayerMonsters = new();
    private const int DefaultChannelRespawnSeconds = 30;
    private long _nextInstanceId;

    public MonsterWorldState(IMonsterResourceRepository repository, IOptions<MonsterSpawnOptions> options,
        IStatResourceRepository statResources = null, IWorldCollision collision = null,
        Stats.IStateCatalog stateCatalog = null, IOptions<MonsterRoamingOptions> roaming = null)
    {
        _repository = repository;
        _stateCatalog = stateCatalog;
        _statResources = statResources;
        _collision = collision?.Map ?? CollisionMap.Empty;
        _options = options.Value;
        _roamingOptions = roaming?.Value ?? new MonsterRoamingOptions();
        Load();
    }

    /// <param name="layer">When given, the monsters added while the server runs are only returned on this layer.</param>
    public IReadOnlyList<MonsterInstance> WithinRange(float x, float y, float range, byte? layer = null)
    {
        var staticMonsters = GetIndex()?.WithinRange(x, y, range) ?? Array.Empty<MonsterInstance>();
        lock (_stateLock)
        {
            var now = ServerClock.Now;
            var roamers = RoamersWithin(x, y, range, layer, now);
            if (_scriptSpawns.Count == 0 && roamers is null) return staticMonsters;
            var result = new List<MonsterInstance>(staticMonsters);
            if (roamers is not null) result.AddRange(roamers);
            // A dungeon or a crowded channel adds hundreds of them, and every step of every player comes through here.
            foreach (var id in _scriptSpawns.Count == 0 ? Array.Empty<long>() : _whereabouts.Near(x, y, range))
            {
                if (!_scriptSpawns.TryGetValue(id, out var monster)) continue;
                if (layer is not null && monster.Layer != layer) continue;
                // Read once: the system clock used to be asked for every moving monster, under this lock.
                var p = _movement.TryGetValue(id, out var move) ? PositionOf(move, now) : (monster.X, monster.Y);
                if (CombatRange.Distance(x, y, p.X, p.Y) <= range) result.Add(monster);
            }
            return result;
        }
    }

    /// <summary>Each room owns its monsters; public spawn templates are never moved to a private layer.</summary>
    public IReadOnlyList<long> SpawnDungeonMonsters(IEnumerable<MonsterSpawnPoint> points)
    {
        lock (_loadLock)
        {
            var sources = points.ToArray();
            var built = sources.Select(source => BuildFrom(new[] { source }, _collision.IsBlocked)).ToArray();
            lock (_stateLock)
            {
                var ids = new List<long>();
                foreach (var (source, monsters) in sources.Zip(built))
                {
                    foreach (var template in monsters)
                    {
                        var monster = template with { InstanceId = _nextInstanceId++ };
                        AddScriptSpawn(monster);
                        _dungeonRegen[monster.InstanceId] = Math.Max(0, source.RespawnSeconds ?? 0);
                        ids.Add(monster.InstanceId);
                    }
                }
                return ids;
            }
        }
    }

    public void RemoveDungeonMonsters(IEnumerable<long> ids)
    {
        lock (_stateLock)
        {
            foreach (var id in ids) Forget(id);
        }
    }

    /// <summary>A monster an instance owned leaves the world with everything that was kept about it.</summary>
    private void Forget(long id)
    {
        _scriptSpawns.Remove(id);
        _standing.Remove(id);
        _leavesAt.Remove(id);
        _respawnAt.Remove(id);
        _dungeonRegen.Remove(id);
        _currentHp.Remove(id);
        _currentMp.Remove(id);
        _damageContributions.Remove(id);
        _firstDamage.Remove(id);
        EndMovement(id);
        _nextMoveAt.Remove(id);
        _returningHome.Remove(id);
        _invincibleReturns.Remove(id);
        _movableAt.Remove(id);
        _states.Remove(id);
        _lifeVersions.Remove(id);
        _skillReady.Remove(id);
        _skillOpportunity.Remove(id);
        _aggro.Remove(id);
        _hate.Remove(id);
        _targetHate.Remove(id);
        _summonHate.Remove(id);
        _escaped.Remove(id);
        _combatStarted.Remove(id);
        _triggerFlags.Remove(id);
    }

    private readonly Dictionary<long, uint> _leavesAt = new();

    /// <summary>Takes away the living reinforcements whose time is over (<c>IsLifeTimeOver</c>); a corpse leaves as any other.</summary>
    public IReadOnlyList<long> RemoveExpired(uint now)
    {
        lock (_stateLock)
        {
            if (_leavesAt.Count == 0) return Array.Empty<long>();
            var over = _leavesAt.Where(leaving => unchecked((int)(now - leaving.Value)) >= 0
                && !_respawnAt.ContainsKey(leaving.Key)).Select(leaving => leaving.Key).ToArray();
            if (over.Length > 0) RemoveDungeonMonsters(over);
            return over;
        }
    }

    /// <summary>
    /// Empties the map tile of a private room. Only that tile: a HuntaHolic room and an overflow channel of the open
    /// world may stand on the same layer number elsewhere.
    /// </summary>
    public void RemoveDungeonLayer(byte layer, int cellX, int cellY)
    {
        lock (_stateLock)
            RemoveDungeonMonsters(_scriptSpawns.Values.Where(m => m.Layer == layer
                && (int)(m.X / 16128) == cellX && (int)(m.Y / 16128) == cellY)
                .Select(m => m.InstanceId).ToArray());
    }

    /// <summary>
    /// Clones layer-0 world monsters inside a <c>UserLimit</c> channel rectangle onto an overflow layer (<paramref name="layer"/> &gt; 0)
    /// so players placed on overflow channels (e.g. Trainee Island layer 1+) have their own live monsters.
    /// </summary>
    public int EnsureChannelLayer(int channelId, byte layer, float minX, float minY, float maxX, float maxY)
    {
        if (layer == 0) return 0;
        var index = GetIndex();
        lock (_stateLock)
        {
            if (_channelLayerMonsters.ContainsKey((channelId, layer))) return 0;
            if (_byId is null)
            {
                _channelLayerMonsters[(channelId, layer)] = Array.Empty<long>();
                return 0;
            }

            var ids = new List<long>();
            foreach (var template in _byId.Values)
            {
                if (template.Layer != 0 || template.X < minX || template.X > maxX || template.Y < minY || template.Y > maxY)
                {
                    continue;
                }

                var clone = template with { InstanceId = _nextInstanceId++, Layer = layer };
                AddScriptSpawn(clone);
                _dungeonRegen[clone.InstanceId] = DefaultChannelRespawnSeconds;
                ids.Add(clone.InstanceId);
            }

            _channelLayerMonsters[(channelId, layer)] = ids.ToArray();
            return ids.Count + CloneRoamingGroups(channelId, layer, minX, minY, maxX, maxY);
        }
    }

    /// <summary>Removes cloned monsters of an overflow <c>UserLimit</c> channel layer once the last player leaves it.</summary>
    public void RemoveChannelLayer(int channelId, byte layer)
    {
        if (layer == 0) return;
        lock (_stateLock)
        {
            if (_channelLayerMonsters.Remove((channelId, layer), out var ids) && ids.Length > 0)
            {
                RemoveDungeonMonsters(ids);
            }

            RemoveRoamingGroups(channelId, layer);
        }
    }

    /// <summary>
    /// Reinforcements start at the caster and spread out. Those of a script inherit its enemy; those of a skill may not,
    /// and leave after <paramref name="lifeTicks"/> when it is not 0.
    /// </summary>
    public IReadOnlyList<(MonsterInstance Instance, MoveOrder Move)> RespawnNearMonster(long sourceId, int monsterId, int count,
        bool sharesEnemy = true, uint lifeTicks = 0)
    {
        if (count <= 0) return Array.Empty<(MonsterInstance, MoveOrder)>();
        lock (_loadLock)
        {
            var templates = BuildFrom(new[] { new MonsterSpawnPoint { MonsterId = monsterId, Count = 1 } });
            if (templates.Count == 0) return Array.Empty<(MonsterInstance, MoveOrder)>();
            lock (_stateLock)
            {
                if (!TryGetInstance(sourceId, out var source) || !IsAlive(sourceId) || GetHp(sourceId) <= 0)
                    return Array.Empty<(MonsterInstance, MoveOrder)>();
                var p = CurrentPosition(sourceId);
                if (!_collision.IsEmpty && _collision.IsBlocked(p.X, p.Y)) return Array.Empty<(MonsterInstance, MoveOrder)>();
                var result = new List<(MonsterInstance, MoveOrder)>();
                for (var i = 0; i < count; i++)
                {
                    var x = p.X + Random.Shared.NextSingle() * 120 - 60;
                    var y = p.Y + Random.Shared.NextSingle() * 120 - 60;
                    if (!HasLineOfSight(p.X, p.Y, x, y)) { x = p.X; y = p.Y; }
                    var instance = templates[0] with
                    {
                        InstanceId = _nextInstanceId++,
                        X = p.X,
                        Y = p.Y,
                        Z = source.Z,
                        Layer = source.Layer,
                        IsDungeonRaidMonster = source.IsDungeonRaidMonster,
                        Combat = source.IsDungeonRaidMonster ? templates[0].Combat?.AsRaid() : templates[0].Combat
                    };
                    AddScriptSpawn(instance);
                    if (lifeTicks > 0) _leavesAt[instance.InstanceId] = unchecked(ServerClock.Now + lifeTicks);
                    if (sharesEnemy && _aggro.TryGetValue(sourceId, out var aggro)) SetAggro(instance.InstanceId, aggro.Enemy);
                    var move = BeginMoveLocked(instance.InstanceId, x, y,
                        MonsterMovement.SpeedByte((instance.Combat?.Plain.MoveSpeed ?? 120) * 3));
                    result.Add((instance, move));
                }
                return result;
            }
        }
    }

    /// <summary>Area skills use current positions, including monsters that moved from another cell.</summary>
    public IReadOnlyList<MonsterInstance> WithinCurrentRange(float x, float y, float range)
    {
        var candidates = new Dictionary<long, MonsterInstance>();
        foreach (var m in WithinRange(x, y, range)) candidates[m.InstanceId] = m;
        lock (_stateLock)
        {
            foreach (var id in _whereabouts.Near(x, y, range))
                if (!candidates.ContainsKey(id) && TryGetInstance(id, out var moved)) candidates[id] = moved;
            var result = new List<MonsterInstance>();
            foreach (var m in candidates.Values)
            {
                var p = CurrentPosition(m.InstanceId);
                if (!_respawnAt.ContainsKey(m.InstanceId) && GetHp(m.InstanceId) > 0
                    && CombatRange.Distance(x, y, p.X, p.Y) <= range) result.Add(m);
            }
            return result;
        }
    }

    public bool IsAlive(long instanceId)
    {
        lock (_stateLock)
        {
            return TryGetInstance(instanceId, out _) && !_respawnAt.ContainsKey(instanceId);
        }
    }


    /// <summary>
    /// Applies a state to a monster, replacing any active instance of the same state and reusing its
    /// handle. Returns the applied buff so the caller can put its handle on the wire.
    /// </summary>
    public ActiveBuff AddState(long instanceId, int stateId, int skillId, int stateLevel, uint startTick,
        uint endTick, StatePulse pulse = null)
    {
        lock (_stateLock)
        {
            if (!_states.TryGetValue(instanceId, out var states))
            {
                states = new List<ActiveBuff>();
                _states[instanceId] = states;
            }

            var existing = states.FindIndex(state => state.StateId == stateId);
            ushort handle;
            if (existing >= 0)
            {
                handle = states[existing].StateHandle;
                states.RemoveAt(existing);
            }
            else
            {
                handle = ++_nextStateHandle;
            }

            var buff = new ActiveBuff(handle, stateId, skillId, stateLevel, startTick, endTick, Pulse: pulse ?? new StatePulse(startTick, 0) { MonsterId = instanceId, MonsterLife = LifeVersion(instanceId) });
            states.Add(buff);
            return buff;
        }
    }

    /// <summary>
    /// <see cref="AddState"/> under the official stacking rule (<see cref="Casting.StateStacking"/>): false when
    /// a stronger or longer state of the same group refuses it; otherwise the states it displaced are in
    /// <paramref name="removed"/> and the applied one, refreshed in place when it was already there, in
    /// <paramref name="applied"/>.
    /// </summary>
    public bool TryAddState(long instanceId, int stateId, int skillId, int stateLevel, uint startTick, uint endTick,
        Casting.StateRule rule, Func<int, Casting.StateRule> rules, out ActiveBuff applied,
        out IReadOnlyList<ActiveBuff> removed, uint sourceHandle = 0, StatePulse pulse = null)
    {
        lock (_stateLock)
        {
            if (TryGetInstance(instanceId, out var monster) && Refuses(monster, rule, stateId))
            {
                applied = default;
                removed = Array.Empty<ActiveBuff>();
                return false;
            }

            if (!_states.TryGetValue(instanceId, out var states))
            {
                states = new List<ActiveBuff>();
                _states[instanceId] = states;
            }

            var decision = Casting.StateStacking.Decide(states, stateId, rule, stateLevel, endTick, rules);
            if (decision.Refused)
            {
                applied = default;
                removed = Array.Empty<ActiveBuff>();
                return false;
            }

            var handle = decision.RefreshIndex >= 0 ? states[decision.RefreshIndex].StateHandle : ++_nextStateHandle;
            var dropped = new List<ActiveBuff>();
            var indices = new List<int>(decision.Removed);
            if (decision.RefreshIndex >= 0)
            {
                indices.Add(decision.RefreshIndex);
            }

            indices.Sort();
            for (var i = indices.Count - 1; i >= 0; i--)
            {
                if (indices[i] != decision.RefreshIndex)
                {
                    dropped.Add(states[indices[i]]);
                }

                states.RemoveAt(indices[i]);
            }

            applied = new ActiveBuff(handle, stateId, skillId, decision.Level, startTick, endTick, sourceHandle, Pulse: pulse);
            states.Add(applied);
            removed = dropped;
            return true;
        }
    }

    public IReadOnlyList<long> StatefulInstances() { lock (_stateLock) return _states.Keys.ToArray(); }
    public bool RemoveState(long instanceId, ActiveBuff state)
    { lock (_stateLock) return _states.TryGetValue(instanceId, out var states) && states.Remove(state); }

    public IReadOnlyList<ActiveBuff> GetStates(long instanceId)
    {
        lock (_stateLock)
        {
            return _states.TryGetValue(instanceId, out var states) && states.Count > 0
                ? states.ToArray()
                : EmptyStates;
        }
    }

    /// <summary>Removes every state whose deadline has passed, across all monsters.</summary>
    public IReadOnlyList<(long InstanceId, ActiveBuff State)> RemoveExpiredStates(uint now, Func<int, bool> periodic = null)
    {
        lock (_stateLock)
        {
            if (_states.Count == 0)
            {
                return Array.Empty<(long, ActiveBuff)>();
            }

            List<(long, ActiveBuff)> expired = null;
            List<long> emptied = null;
            foreach (var (instanceId, states) in _states)
            {
                for (var i = states.Count - 1; i >= 0; i--)
                {
                    if (states[i].EndTick == uint.MaxValue || unchecked((int)(now - states[i].EndTick)) < 0
                        || (now == states[i].EndTick && periodic?.Invoke(states[i].StateId) == true))
                    {
                        continue;
                    }

                    expired ??= new List<(long, ActiveBuff)>();
                    expired.Add((instanceId, states[i]));
                    states.RemoveAt(i);
                }

                if (states.Count == 0)
                {
                    // Keep the map sparse: a monster that once had a state must not keep an empty list.
                    emptied ??= new List<long>();
                    emptied.Add(instanceId);
                }
            }

            if (emptied is not null)
            {
                foreach (var instanceId in emptied)
                {
                    _states.Remove(instanceId);
                }
            }

            return (IReadOnlyList<(long, ActiveBuff)>)expired ?? Array.Empty<(long, ActiveBuff)>();
        }
    }

    /// <summary>Drops every state of one monster: a corpse keeps no debuff.</summary>
    public IReadOnlyList<ActiveBuff> ClearStates(long instanceId)
    {
        lock (_stateLock)
        {
            if (!_states.Remove(instanceId, out var states) || states.Count == 0)
            {
                return EmptyStates;
            }

            return states.ToArray();
        }
    }

    /// <summary>
    /// Fills <paramref name="candidates"/> with the monsters of <paramref name="instanceIds"/> that could
    /// acquire a target on sight — aggressive, alive and not already in combat — with their current
    /// position, under one acquisition of the state lock.
    /// </summary>
    /// <remarks>
    /// The AI tick used to ask four questions per visible monster per player, each taking this lock on
    /// its own, every 300 ms, while the movement and combat ticks and the client threads wait on the
    /// same lock.
    /// </remarks>
    public void CollectAcquireCandidates(IReadOnlyList<long> instanceIds,
        List<(MonsterInstance Instance, float X, float Y)> candidates)
    {
        candidates.Clear();
        var byId = _byId;
        if (byId is null)
        {
            return;
        }

        lock (_stateLock)
        {
            foreach (var instanceId in instanceIds)
            {
                if (!TryGetInstance(instanceId, out var instance) || !instance.FirstAttack
                    || _aggro.ContainsKey(instanceId) || _respawnAt.ContainsKey(instanceId)
                    || BlockedActionsLocked(instanceId) == Combat.ActionBlock.Everything)
                {
                    continue;
                }

                var (x, y) = CurrentPosition(instanceId);
                candidates.Add((instance, x, y));
            }
        }
    }

    /// <summary>
    /// Gives <paramref name="enemy"/> to every living, idle monster among <paramref name="instanceIds"/> that
    /// joins <paramref name="leader"/>'s group attack (<see cref="MonsterAiRules.JoinsGroupAttack"/>). The ids
    /// are the monsters the enemy sees: one it does not see could not reach it, and would drop it at once.
    /// </summary>
    public int RallyGroup(MonsterInstance leader, IReadOnlyList<long> instanceIds, GameClient enemy)
    {
        var byId = _byId;
        if (byId is null || !leader.GroupFirstAttack || leader.MonsterGroup == 0)
        {
            return 0;
        }

        var rallied = 0;
        lock (_stateLock)
        {
            var (lx, ly) = CurrentPosition(leader.InstanceId);
            foreach (var instanceId in instanceIds)
            {
                if (!TryGetInstance(instanceId, out var member)
                    || _aggro.ContainsKey(instanceId) || _respawnAt.ContainsKey(instanceId))
                {
                    continue;
                }

                var (mx, my) = CurrentPosition(instanceId);
                if (MonsterAiRules.JoinsGroupAttack(leader, lx, ly, member, mx, my))
                {
                    AddHateAlone(instanceId, enemy, 1);
                    rallied++;
                }
            }
        }

        return rallied;
    }

    public bool TryGetInstance(long instanceId, out MonsterInstance instance)
    {
        lock (_stateLock)
            if (_scriptSpawns.TryGetValue(instanceId, out instance)) return true;
        if (_byId != null && _byId.TryGetValue(instanceId, out instance))
        {
            return true;
        }

        lock (_stateLock)
        {
            if (_roamers.TryGetValue(instanceId, out var roamer))
            {
                instance = roamer.Instance;
                return true;
            }
        }

        instance = default;
        return false;
    }

    public (float X, float Y) GetPosition(long instanceId)
    {
        lock (_stateLock)
        {
            return CurrentPosition(instanceId);
        }
    }

    /// <summary>The current position, interpolated from the active move; assumes the state lock is held.</summary>
    private (float X, float Y) CurrentPosition(long instanceId)
    {
        if (!_movement.TryGetValue(instanceId, out var move))
        {
            return Origin(instanceId);
        }

        return PositionOf(move, ServerClock.Now);
    }

    private static (float X, float Y) PositionOf(Movement move, uint now) => move.Path is null
        ? MonsterMovement.PositionAt(move.StartX, move.StartY, move.DestX, move.DestY, move.StartTick, move.EndTick, now)
        : MonsterMovement.PositionAlong(move.StartX, move.StartY, move.Path, move.Ends, move.StartTick, now);

    /// <summary>
    /// Starts a move from the monster's current position toward a destination, interpolated over time
    /// like the client. Returns the order so the caller can broadcast the matching <c>TS_SC_MOVE</c>
    /// with the same start tick and speed.
    /// </summary>
    public MoveOrder BeginMove(long instanceId, float destX, float destY, byte speed)
    {
        lock (_stateLock)
        {
            return BeginMoveLocked(instanceId, destX, destY, speed);
        }
    }

    private MoveOrder BeginMoveLocked(long instanceId, float destX, float destY, byte speed)
    {
        var (startX, startY) = CurrentPosition(instanceId);
        var length = CombatRange.Distance(startX, startY, destX, destY);
        var start = ServerClock.Now;
        var end = MonsterMovement.EndTick(start, length, speed);

        SetMovement(instanceId, new Movement(startX, startY, destX, destY, speed, start, end));
        return new MoveOrder(destX, destY, speed, start);
    }

    private MoveOrder BeginPathLocked(long instanceId, IReadOnlyList<(float X, float Y)> path, byte speed)
    {
        if (path.Count == 1)
        {
            return BeginMoveLocked(instanceId, path[0].X, path[0].Y, speed);
        }

        var (startX, startY) = CurrentPosition(instanceId);
        var start = ServerClock.Now;
        var ends = MonsterMovement.PathEndTicks(startX, startY, path, start, speed);
        var (destX, destY) = path[^1];

        SetMovement(instanceId, new Movement(startX, startY, destX, destY, speed, start, ends[^1], path, ends));
        return new MoveOrder(destX, destY, speed, start, path);
    }

    /// <summary>
    /// Walks the monster toward (destX, destY) around the obstacles: straight when the line is free,
    /// along a found path otherwise, and not at all — null — when no path is found, so it never walks
    /// through a wall.
    /// </summary>
    public MoveOrder? BeginWalk(long instanceId, float destX, float destY, byte speed)
    {
        var from = GetPosition(instanceId);
        var plan = Plan(from, destX, destY);
        lock (_stateLock)
        {
            var path = StillGoodLocked(instanceId, from, plan, destX, destY);
            return path is null ? null : BeginPathLocked(instanceId, path, speed);
        }
    }

    /// <summary>
    /// The waypoints to (destX, destY), or null when blocked. Asked without the state lock: a hard path takes milliseconds,
    /// and every fight of the server waits behind that lock.
    /// </summary>
    private List<(float X, float Y)> Plan((float X, float Y) from, float destX, float destY)
    {
        if (_collision.IsEmpty || !_collision.IsWalkBlocked(from.X, from.Y, destX, destY))
        {
            return new List<(float X, float Y)> { (destX, destY) };
        }

        return PathFinder.Find(_collision, from.X, from.Y, destX, destY);
    }

    /// <summary>What a walking monster covers while its path is sought is nothing; a push meanwhile makes the plan wrong.</summary>
    private const float PlanDrift = 30f;

    private List<(float X, float Y)> StillGoodLocked(long instanceId, (float X, float Y) from, List<(float X, float Y)> plan,
        float destX, float destY)
    {
        var now = CurrentPosition(instanceId);
        return CombatRange.Distance(from.X, from.Y, now.X, now.Y) <= PlanDrift ? plan : Plan(now, destX, destY);
    }

    public bool CanMove(long instanceId, uint now)
    {
        lock (_stateLock)
        {
            return !_movableAt.TryGetValue(instanceId, out var tick) || unchecked((int)(now - tick)) >= 0;
        }
    }

    public void SetMovableAt(long instanceId, uint tick)
    {
        lock (_stateLock)
        {
            // A push holds a monster longer than the swing it interrupts, and the other way round: the later one wins.
            if (_movableAt.TryGetValue(instanceId, out var held) && unchecked((int)(held - tick)) > 0) return;
            _movableAt[instanceId] = tick;
        }
    }

    public bool IsMoving(long instanceId)
    {
        lock (_stateLock)
        {
            return IsMovingLocked(instanceId);
        }
    }

    private bool IsMovingLocked(long instanceId)
    {
        return _movement.TryGetValue(instanceId, out var move)
            && unchecked((int)(ServerClock.Now - move.EndTick)) < 0;
    }

    /// <summary>
    /// Freezes the monster at its current position, so it stands still to attack rather than sliding
    /// through the swing on a chase move that is still playing. Returns where it stopped.
    /// </summary>
    public (float X, float Y) StopMove(long instanceId)
    {
        lock (_stateLock)
        {
            var (x, y) = CurrentPosition(instanceId);
            var now = ServerClock.Now;
            SetMovement(instanceId, new Movement(x, y, x, y, 0, now, now));
            return (x, y);
        }
    }

    /// <summary>
    /// Walks the monster back to a position and suppresses idle wander until it arrives, so the return
    /// is one uninterrupted walk rather than being hijacked by a fresh wander destination. An
    /// <paramref name="invincible"/> one cannot be struck on its way (<c>comeBackHome( true )</c>).
    /// </summary>
    public MoveOrder ReturnHome(long instanceId, float homeX, float homeY, byte speed, bool invincible = false)
    {
        var from = GetPosition(instanceId);
        var plan = Plan(from, homeX, homeY);
        lock (_stateLock)
        {
            // Home is reached whatever happens: around the obstacles when a path exists, straight otherwise
            // (a monster left stranded away from home would keep its aggro state).
            var path = StillGoodLocked(instanceId, from, plan, homeX, homeY);
            var order = path is null
                ? BeginMoveLocked(instanceId, homeX, homeY, speed)
                : BeginPathLocked(instanceId, path, speed);
            _returningHome.Add(instanceId);
            if (invincible) _invincibleReturns.Add(instanceId);
            else _invincibleReturns.Remove(instanceId);
            return order;
        }
    }

    /// <summary>Whether the monster is still walking home from beyond its chase range.</summary>
    public bool IsInvincible(long instanceId)
    {
        lock (_stateLock)
        {
            if (!_invincibleReturns.Contains(instanceId)) return false;
            if (_returningHome.Contains(instanceId) && IsMovingLocked(instanceId)) return true;
            _invincibleReturns.Remove(instanceId);
            return false;
        }
    }

    public bool TryGetMoveDestination(long instanceId, out float x, out float y)
    {
        lock (_stateLock)
        {
            if (_movement.TryGetValue(instanceId, out var move))
            {
                x = move.DestX;
                y = move.DestY;
                return true;
            }
        }

        x = 0f;
        y = 0f;
        return false;
    }

    public bool TryBeginWander(long instanceId, DateTime now, byte speed, out MoveOrder order)
    {
        order = default;

        // StructMonster::IsMovable: a trap (the towns' training scarecrows), a connector or an immortal dummy stands.
        if (TryGetInstance(instanceId, out var self) && !MonsterFightType.IsMovable(self.FightType))
        {
            return false;
        }

        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId))
            {
                return false;
            }

            // A monster in combat is driven by the AI service, one of a patrol by its group (SetWandering(false)).
            if (_aggro.ContainsKey(instanceId) || _roamers.ContainsKey(instanceId))
            {
                return false;
            }

            // IsActable and IsMovable: held by a state, it stays where it is.
            if ((BlockedActionsLocked(instanceId) & Combat.ActionBlock.Move) != 0)
            {
                return false;
            }

            // A HuntaHolic respawn entry with is_wandering = 0 stands where it was spawned.
            if (_standing.Contains(instanceId))
            {
                return false;
            }

            // A monster still walking home after a drop is left alone until it arrives.
            if (_returningHome.Contains(instanceId))
            {
                if (IsMovingLocked(instanceId))
                {
                    return false;
                }

                _returningHome.Remove(instanceId);
            }

            if (!_nextMoveAt.TryGetValue(instanceId, out var next))
            {
                _nextMoveAt[instanceId] = now.AddMilliseconds(Random.Shared.Next(FirstMoveMinMs, FirstMoveMaxMs));
                return false;
            }

            if (next > now)
            {
                return false;
            }

            if (!TryGetInstance(instanceId, out var instance))
            {
                return false;
            }

            var angle = Random.Shared.NextDouble() * Math.PI * 2;
            var distance = WanderRadiusMin + Random.Shared.NextDouble() * (WanderRadiusMax - WanderRadiusMin);
            var destX = instance.X + (float)(Math.Cos(angle) * distance);
            var destY = instance.Y + (float)(Math.Sin(angle) * distance);
            _nextMoveAt[instanceId] = now.AddMilliseconds(NextInterval());

            // The official wander refuses a blocked destination (StructMonster::processMove, NGemity
            // Monster::processWalk: IsBlocked); a wander that would cross an obstacle is refused as well
            // rather than routed: the monster simply tries again next time.
            var (fromX, fromY) = CurrentPosition(instanceId);
            if (!_collision.IsEmpty
                && (_collision.IsBlocked(destX, destY) || _collision.IsWalkBlocked(fromX, fromY, destX, destY)))
            {
                return false;
            }

            if (instance.Combat is { } combat)
            {
                speed = MonsterMovement.SpeedByte(combat.Plain.MoveSpeed);
            }

            order = BeginMoveLocked(instanceId, destX, destY, speed);
            return true;
        }
    }

    public int GetHp(long instanceId)
    {
        lock (_stateLock)
        {
            if (_currentHp.TryGetValue(instanceId, out var hp))
            {
                return hp;
            }
        }

        return MaxHp(instanceId);
    }

    private readonly Dictionary<long, Dictionary<GameClient, long>> _damageContributions = new();
    private readonly Dictionary<long, (GameClient Player, uint Tick)> _firstDamage = new();

    public MonsterDamageLedger TakeDamageContributions(long instanceId)
    {
        lock (_stateLock)
        {
            if (!_damageContributions.Remove(instanceId, out var damage)) return null;
            var first = _firstDamage[instanceId];
            _firstDamage.Remove(instanceId);
            return new MonsterDamageLedger(damage.Select(d => (d.Key, d.Value)).ToArray(), first.Player, first.Tick);
        }
    }

    public int ApplyDamage(long instanceId, int damage, GameClient contributor = null, uint tick = 0)
    {
        lock (_stateLock)
        {
            if (!_currentHp.TryGetValue(instanceId, out var hp))
            {
                hp = MaxHp(instanceId);
            }

            if (_respawnAt.ContainsKey(instanceId)) return 0;
            var dealt = Math.Min(hp, Math.Max(0, damage));
            if (dealt > 0 && contributor is not null)
            {
                if (!_damageContributions.TryGetValue(instanceId, out var contributions))
                {
                    contributions = new Dictionary<GameClient, long>();
                    _damageContributions.Add(instanceId, contributions);
                    _firstDamage[instanceId] = (contributor, tick);
                }
                contributions[contributor] = CombatRewards.AddProgress(contributions.GetValueOrDefault(contributor), dealt);
            }
            hp -= dealt;
            _currentHp[instanceId] = hp;
            return hp;
        }
    }

    public void Kill(long instanceId, DateTime respawnAt)
    {
        TryKill(instanceId, respawnAt);
    }

    /// <summary>Claims the death once, so simultaneous hits cannot duplicate rewards or quest credit.</summary>
    public bool TryKill(long instanceId, DateTime respawnAt)
    {
        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId)) return false;
            _currentHp[instanceId] = 0;
            _respawnAt[instanceId] = _dungeonRegen.TryGetValue(instanceId, out var period) && period > 0
                ? DateTime.UtcNow.AddSeconds(period)
                : _roamers.TryGetValue(instanceId, out var roamer) ? RoamerReturnsAt(roamer) : respawnAt;
            // A corpse chases nothing and a respawn inherits no target, the same rule as its states.
            _aggro.Remove(instanceId);
            _hate.Remove(instanceId);
            _targetHate.Remove(instanceId);
            _escaped.Remove(instanceId);
            _returningHome.Remove(instanceId);
            _movableAt.Remove(instanceId);
            _skillReady.Remove(instanceId);
            _triggerFlags.Remove(instanceId);
            _lifeVersions[instanceId] = _lifeVersions.GetValueOrDefault(instanceId) + 1;
            _skillOpportunity.Remove(instanceId);
            _combatStarted.Remove(instanceId);
            return true;
        }
    }

    /// <summary>Whether <paramref name="skillId"/> is off cooldown for this monster at <paramref name="now"/>.</summary>
    public bool IsSkillReady(long instanceId, int skillId, uint now)
    {
        lock (_stateLock)
        {
            return !_skillReady.TryGetValue(instanceId, out var ready)
                   || !ready.TryGetValue(skillId, out var tick)
                   || unchecked((int)(now - tick)) >= 0;
        }
    }

    public void SetSkillCooldown(long instanceId, int skillId, uint readyTick)
    {
        lock (_stateLock)
        {
            if (!_skillReady.TryGetValue(instanceId, out var ready))
            {
                ready = new Dictionary<int, uint>();
                _skillReady[instanceId] = ready;
            }

            ready[skillId] = readyTick;
        }
    }

    /// <summary>
    /// Restores up to <paramref name="amount"/> HP to a living monster, capped at its maximum, and returns
    /// what it really gained. A corpse gains nothing.
    /// </summary>
    public int GetMp(long instanceId)
    {
        lock (_stateLock) return _currentMp.TryGetValue(instanceId, out var mp) ? mp
            : TryGetInstance(instanceId, out var instance) ? instance.Combat?.MaxMp ?? 0 : 0;
    }

    /// <summary>Creature MP adjustment, capped to its current stat maximum; corpses cannot regenerate.</summary>
    public int ChangeMp(long instanceId, int amount, int maximum)
    {
        lock (_stateLock)
        {
            if (!IsAlive(instanceId) || GetHp(instanceId) <= 0) return 0;
            var old = GetMp(instanceId);
            var current = (int)Math.Clamp((long)old + amount, 0, Math.Max(0, maximum));
            _currentMp[instanceId] = current;
            return current - old;
        }
    }

    public int Heal(long instanceId, int amount, int? maximum = null)
    {
        if (amount <= 0)
        {
            return 0;
        }

        lock (_stateLock)
        {
            var max = maximum ?? MaxHp(instanceId);
            var hp = _currentHp.TryGetValue(instanceId, out var current) ? current : max;
            if (hp <= 0 || _respawnAt.ContainsKey(instanceId))
            {
                return 0;
            }

            var healed = Math.Min(amount, max - hp);
            if (healed > 0)
            {
                _currentHp[instanceId] = hp + healed;
            }

            return Math.Max(0, healed);
        }
    }

    /// <summary>
    /// Points a monster at a player. An existing target on the same client keeps its attack cooldown
    /// so retaliation cannot reset the swing timer; a new target may strike at once. The position the
    /// monster held when it first acquired is remembered, so on drop it walks back to exactly where it
    /// was rather than to its spawn origin.
    /// </summary>
    public void SetAggro(long instanceId, GameClient enemy)
    {
        lock (_stateLock)
        {
            if (_aggro.TryGetValue(instanceId, out var current) && current.Enemy == enemy)
            {
                return;
            }

            var (homeX, homeY) = CurrentPosition(instanceId);
            _aggro[instanceId] = new AggroTarget(enemy, 0, homeX, homeY);
            _triggerFlags.Remove(instanceId);
            _skillOpportunity.Remove(instanceId);
            _combatStarted[instanceId] = ServerClock.Now;
            // Re-acquiring cancels any in-progress return home.
            _returningHome.Remove(instanceId);
        }
    }

    /// <summary>The position a monster held before it aggroed, to return to when it drops the target.</summary>
    public bool TryGetAggroHome(long instanceId, out float x, out float y)
    {
        lock (_stateLock)
        {
            if (_aggro.TryGetValue(instanceId, out var target))
            {
                x = target.HomeX;
                y = target.HomeY;
                return true;
            }
        }

        x = 0f;
        y = 0f;
        return false;
    }

    public bool TryGetAggro(long instanceId, out GameClient enemy, out uint nextAttackTick)
    {
        lock (_stateLock)
        {
            if (_aggro.TryGetValue(instanceId, out var target))
            {
                enemy = target.Enemy;
                nextAttackTick = target.NextAttackTick;
                return true;
            }
        }

        enemy = null;
        nextAttackTick = 0;
        return false;
    }

    /// <summary>A snapshot of every monster currently in combat, for the AI tick to act on.</summary>
    public IReadOnlyList<(long InstanceId, GameClient Enemy, uint NextAttackTick)> SnapshotAggro()
    {
        lock (_stateLock)
        {
            if (_aggro.Count == 0)
            {
                return Array.Empty<(long, GameClient, uint)>();
            }

            var snapshot = new List<(long, GameClient, uint)>(_aggro.Count);
            foreach (var pair in _aggro)
            {
                snapshot.Add((pair.Key, pair.Value.Enemy, pair.Value.NextAttackTick));
            }

            return snapshot;
        }
    }

    public void SetNextAttack(long instanceId, uint nextAttackTick)
    {
        lock (_stateLock)
        {
            if (_aggro.TryGetValue(instanceId, out var target))
            {
                _aggro[instanceId] = target with { NextAttackTick = nextAttackTick };
            }
        }
    }

    public void ClearAggro(long instanceId)
    {
        lock (_stateLock)
        {
            _aggro.Remove(instanceId);
            _skillOpportunity.Remove(instanceId);
            _combatStarted.Remove(instanceId);
            _triggerFlags.Remove(instanceId);
            _hate.Remove(instanceId);
            _targetHate.Remove(instanceId);
            _summonHate.Remove(instanceId);
        }
    }

    /// <summary>
    /// A summon hit the monster: the hate goes to its master's entry (the monster's target is a player's side), and
    /// the summon's share of it is remembered, so the monster turns on the summon while the summon earned more of
    /// that hate than its master did.
    /// </summary>
    public void AddSummonHate(long instanceId, GameClient master, uint summonHandle, int amount)
    {
        AddSummonHateAlone(instanceId, master, summonHandle, amount);
        if (summonHandle == 0 || ShareWithPatrol(instanceId, master, summonHandle, amount)) return;
        CallKin(instanceId, master, summonHandle, amount);
    }

    private void AddSummonHateAlone(long instanceId, GameClient master, uint summonHandle, int amount)
    {
        if (master is null || summonHandle == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId))
            {
                return;
            }

            EngagePatrol(instanceId, master, summonHandle);
            AddHateAlone(instanceId, master, amount);
            if (!_summonHate.TryGetValue(instanceId, out var shares))
            {
                shares = new Dictionary<GameClient, (uint, int)>();
                _summonHate[instanceId] = shares;
            }

            shares.TryGetValue(master, out var share);
            var hate = share.Handle == summonHandle
                ? (int)Math.Clamp((long)share.Hate + amount, 0L, int.MaxValue)
                : Math.Max(0, amount);
            shares[master] = (summonHandle, hate);
        }
    }

    /// <summary>A share, in percent, of the hate a summon drew is forgotten: its own part and what it added to its master's.</summary>
    public void ReduceSummonHate(long instanceId, GameClient master, uint summonHandle, float percent)
    {
        if (master is null) return;
        lock (_stateLock)
        {
            if (!_summonHate.TryGetValue(instanceId, out var shares) || !shares.TryGetValue(master, out var share)
                || share.Handle != summonHandle || share.Hate <= 0) return;
            var forgotten = (int)(share.Hate * Math.Clamp(percent, 0f, 100f) / 100f);
            shares[master] = (summonHandle, share.Hate - forgotten);
            ReduceHate(instanceId, master, 0f, forgotten);
        }
    }

    /// <summary>
    /// Whether the monster's hate toward <paramref name="master"/> is mostly its summon's: the monster then fights the
    /// summon (<paramref name="summonHandle"/>) rather than the player.
    /// </summary>
    public bool TryGetSummonFocus(long instanceId, GameClient master, out uint summonHandle)
    {
        lock (_stateLock)
        {
            summonHandle = 0;
            if (master is null || !_summonHate.TryGetValue(instanceId, out var shares)
                || !shares.TryGetValue(master, out var share) || share.Hate <= 0)
            {
                return false;
            }

            var total = _hate.TryGetValue(instanceId, out var list) ? list.GetValueOrDefault(master).Amount : 0;
            if (share.Hate <= total - share.Hate)
            {
                return false;
            }

            summonHandle = share.Handle;
            return true;
        }
    }

    /// <summary>
    /// A summon left the fight (dead, sent back): its share of the hate is struck off. A master left with no hate of
    /// their own is no one's enemy any more, and a monster that was fighting them moves to its next enemy or home.
    /// </summary>
    public IReadOnlyList<long> ForgetSummon(GameClient master, uint summonHandle)
    {
        lock (_stateLock)
        {
            var dropped = new List<long>();
            foreach (var (instanceId, shares) in _summonHate.ToList())
            {
                if (!shares.TryGetValue(master, out var share) || share.Handle != summonHandle)
                {
                    continue;
                }

                shares.Remove(master);
                if (!_hate.TryGetValue(instanceId, out var list) || !list.TryGetValue(master, out var held))
                {
                    continue;
                }

                var own = held.Amount - share.Hate;
                var targeted = _aggro.TryGetValue(instanceId, out var current) && current.Enemy == master;
                if (own > 0)
                {
                    list[master] = held with { Amount = own };
                    if (targeted)
                    {
                        _targetHate[instanceId] = own;
                    }

                    continue;
                }

                if (targeted)
                {
                    DropTarget(instanceId);
                    dropped.Add(instanceId);
                }
                else
                {
                    list.Remove(master);
                }
            }

            return dropped;
        }
    }


    /// <summary>
    /// <c>StructMonster::addHate</c> (2012-11 <c>0x1400b6710</c>): <paramref name="amount"/> more hate toward
    /// <paramref name="enemy"/>, never below 0. A monster with no target takes this one; a monster with a target
    /// switches only when this enemy's hate is strictly above what the target held. A dead monster hates nobody.
    /// Unless <paramref name="alone"/>, the monster calls its kin (<see cref="MonsterAiRules.AnswersTheCall"/>).
    /// </summary>
    public void AddHate(long instanceId, GameClient enemy, int amount, bool alone = false)
    {
        AddHateAlone(instanceId, enemy, amount);
        if (ShareWithPatrol(instanceId, enemy, 0, amount) || alone) return;
        CallKin(instanceId, enemy, 0, amount);
    }

    /// <summary>
    /// The hate goes to every member of the group the enemy sees: one it does not see could not reach it, and would drop it
    /// at once. The visible monsters are read before the state lock: that is the order of the two locks everywhere.
    /// </summary>
    private void CallKin(long instanceId, GameClient enemy, uint summonHandle, int amount)
    {
        if (enemy is null || amount < 0 || !TryGetInstance(instanceId, out var struck) || !struck.CallsItsKin || struck.MonsterGroup == 0) return;
        long[] seen;
        lock (enemy.ConnectionInfo.MonsterVisibilityLock) seen = enemy.ConnectionInfo.SpawnedMonsters.Keys.ToArray();
        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId)) return;
            var (x, y) = CurrentPosition(instanceId);
            foreach (var id in seen)
            {
                if (!TryGetInstance(id, out var member) || member.MonsterGroup != struck.MonsterGroup) continue;
                var (mx, my) = CurrentPosition(id);
                if (!MonsterAiRules.AnswersTheCall(struck, x, y, member, mx, my)) continue;
                if (summonHandle == 0) AddHateAlone(id, enemy, amount);
                else AddSummonHateAlone(id, enemy, summonHandle, amount);
            }
        }
    }

    /// <summary>
    /// <c>processFirstAttack</c>, <c>IsBattleRevenger</c>: an idle monster that does not strike first takes the enemy of a
    /// monster it sees fighting.
    /// </summary>
    public void JoinBattles(IReadOnlyList<long> instanceIds)
    {
        List<(long Id, GameClient Enemy)> joining = null;
        lock (_stateLock)
        {
            if (_aggro.Count == 0) return;
            foreach (var id in instanceIds)
            {
                if (!TryGetInstance(id, out var idle) || !idle.JoinsBattles || idle.FirstAttack || _aggro.ContainsKey(id)
                    || _respawnAt.ContainsKey(id) || !MonsterFightType.CanAttack(idle.FightType)
                    || BlockedActionsLocked(id) == Combat.ActionBlock.Everything) continue;
                var (x, y) = CurrentPosition(id);
                foreach (var other in instanceIds)
                {
                    // A monster attacks once it has struck.
                    if (!_aggro.TryGetValue(other, out var fight) || fight.NextAttackTick == 0 || !TryGetInstance(other, out var fighter)
                        || fighter.Layer != idle.Layer) continue;
                    var (fx, fy) = CurrentPosition(other);
                    if (MonsterAiRules.Distance(x, y, fx, fy) > MonsterAiRules.ScaledVisibleRange(idle.VisibleRange)) continue;
                    (joining ??= new List<(long, GameClient)>()).Add((id, fight.Enemy));
                    break;
                }
            }
        }

        if (joining is null) return;
        foreach (var (id, enemy) in joining) AddHate(id, enemy, 1);
    }

    /// <summary>A cast revenger turns on whoever starts a harmful spell on it, before the spell lands.</summary>
    public void AnswerCast(long instanceId, GameClient caster, uint summonHandle = 0)
    {
        if (!TryGetInstance(instanceId, out var instance) || !instance.AnswersCasts) return;
        if (summonHandle == 0) AddHate(instanceId, caster, 1);
        else AddSummonHate(instanceId, caster, summonHandle, 1);
    }

    private void AddHateAlone(long instanceId, GameClient enemy, int amount)
    {
        if (enemy is null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId))
            {
                return;
            }

            EngagePatrol(instanceId, enemy, 0);
            var list = HateList(instanceId);
            var now = ServerClock.Now;
            if (!list.TryGetValue(enemy, out var held)) held = Recall(instanceId, enemy, now);
            var hate = (int)Math.Clamp((long)held.Amount + amount, 0L, int.MaxValue);
            list[enemy] = held with { Amount = hate, Since = now };

            if (!_aggro.TryGetValue(instanceId, out var current))
            {
                SetAggro(instanceId, enemy);
                _targetHate[instanceId] = hate;
                return;
            }

            if (current.Enemy == enemy)
            {
                _targetHate[instanceId] = hate;
                return;
            }

            if (hate > _targetHate.GetValueOrDefault(instanceId))
            {
                _aggro[instanceId] = current with { Enemy = enemy };
                _targetHate[instanceId] = hate;
            }
        }
    }

    /// <summary>
    /// <c>StructCreature::AddHateToEnemyList</c>: every monster hating <paramref name="helped"/> hates
    /// <paramref name="helper"/> <paramref name="amount"/> more — a heal draws the attention of the healed
    /// player's enemies.
    /// </summary>
    public void AddHateFromHelp(GameClient helped, GameClient helper, int amount, uint helperSummon = 0)
    {
        if (amount == 0 || helped is null)
        {
            return;
        }

        List<long> monsters = null;
        lock (_stateLock)
        {
            foreach (var (instanceId, list) in _hate)
            {
                if (list.ContainsKey(helped))
                {
                    (monsters ??= new List<long>()).Add(instanceId);
                }
            }
        }

        if (monsters is null)
        {
            return;
        }

        foreach (var instanceId in monsters)
        {
            if (helperSummon == 0) AddHate(instanceId, helper, amount);
            else AddSummonHate(instanceId, helper, helperSummon, amount);
        }
    }

    /// <summary>How much <paramref name="instanceId"/> hates <paramref name="enemy"/>; 0 when not at all.</summary>
    public int GetHate(long instanceId, GameClient enemy)
    {
        lock (_stateLock)
        {
            return _hate.TryGetValue(instanceId, out var list) && list.TryGetValue(enemy, out var hate) ? hate.Amount : 0;
        }
    }

    /// <summary>Reduces <paramref name="enemy"/>'s hate by <paramref name="percent"/> (0..100) and <paramref name="flat"/>, re-selecting the top target if needed.</summary>
    public void ReduceHate(long instanceId, GameClient enemy, float percent, int flat = 0)
    {
        if (enemy is null) return;
        lock (_stateLock)
        {
            if (!_hate.TryGetValue(instanceId, out var list) || !list.TryGetValue(enemy, out var held) || held.Amount <= 0)
            {
                return;
            }

            var reduction = (int)(held.Amount * Math.Clamp(percent, 0f, 100f) / 100f) + Math.Max(0, flat);
            var next = Math.Max(0, held.Amount - reduction);
            list[enemy] = held with { Amount = next, Since = ServerClock.Now };

            if (_aggro.TryGetValue(instanceId, out var current) && current.Enemy == enemy)
            {
                GameClient best = enemy;
                var bestHate = next;
                foreach (var (candidate, value) in list)
                {
                    if (value.Amount > bestHate)
                    {
                        best = candidate;
                        bestHate = value.Amount;
                    }
                }

                _aggro[instanceId] = current with { Enemy = best };
                _targetHate[instanceId] = bestHate;
            }
        }
    }

    /// <summary>Forces a monster to target <paramref name="enemy"/> (provoke/taunt), ensuring its hate is at least above the current target's.</summary>
    public void ForceAggro(long instanceId, GameClient enemy, int bonusHate = 0)
    {
        if (enemy is null) return;
        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId)) return;
            EngagePatrol(instanceId, enemy, 0);
            var list = HateList(instanceId);
            var currentTop = _targetHate.GetValueOrDefault(instanceId);
            var now = ServerClock.Now;
            if (!list.TryGetValue(enemy, out var held)) held = Recall(instanceId, enemy, now);
            var hate = (int)Math.Clamp(Math.Max((long)held.Amount, (long)currentTop + 1L) + Math.Max(0, bonusHate), 1L, int.MaxValue);
            list[enemy] = held with { Amount = hate, Since = now };
            SetAggro(instanceId, enemy);
            _targetHate[instanceId] = hate;
        }
    }

    /// <summary>
    /// <c>IsKnockbackable</c>: neither a boss (<c>monster_type</c> from the third high star up) nor a monster that never moves.
    /// </summary>
    public static bool IsPushable(MonsterInstance monster) =>
        MonsterFightType.IsMovable(monster.FightType) && !IsBoss(monster);

    /// <summary><c>StructMonster::IsBossMonster</c>.</summary>
    public static bool IsBoss(MonsterInstance monster) => monster.MonsterType >= FirstBossType;

    private const int FirstBossType = 11;
    private const int PushSteps = 16;

    /// <summary>
    /// Pushes a living monster away from (<paramref name="fromX"/>, <paramref name="fromY"/>) by <paramref name="distance"/>,
    /// up to the first obstacle.
    /// </summary>
    public bool TryKnockback(long instanceId, float fromX, float fromY, float distance, out float destX, out float destY)
    {
        destX = 0;
        destY = 0;
        if (distance <= 0) return false;
        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId)) return false;
            var (mx, my) = CurrentPosition(instanceId);
            var dx = mx - fromX;
            var dy = my - fromY;
            var len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 0.001f) { dx = 1f; dy = 0f; len = 1f; }
            (destX, destY) = PushedTo(mx, my, dx / len, dy / len, distance);

            var now = ServerClock.Now;
            SetMovement(instanceId, new Movement(destX, destY, destX, destY, 0, now, now));
            return true;
        }
    }

    /// <summary>A monster moved by its own skill: it stands there.</summary>
    public void Place(long instanceId, float x, float y)
    {
        lock (_stateLock)
        {
            if (_respawnAt.ContainsKey(instanceId)) return;
            var now = ServerClock.Now;
            SetMovement(instanceId, new Movement(x, y, x, y, 0, now, now));
        }
    }

    /// <summary>Where a push along a direction stops: at its distance, or short of the first obstacle on the way.</summary>
    public (float X, float Y) PushedTo(float x, float y, float dirX, float dirY, float distance)
    {
        for (var step = PushSteps; step > 0; step--)
        {
            var length = distance * step / PushSteps;
            var toX = x + dirX * length;
            var toY = y + dirY * length;
            if (_collision.IsEmpty || !_collision.IsBlocked(toX, toY) && !_collision.IsWalkBlocked(x, y, toX, toY))
                return (toX, toY);
        }

        return (x, y);
    }

    /// <summary>
    /// <c>StructMonster::findNextEnemy</c>: the current target is struck off the hate list and the most hated
    /// remaining enemy becomes the target. False, with the whole aggro cleared, when nobody is left.
    /// </summary>
    public bool DropTarget(long instanceId)
    {
        lock (_stateLock)
        {
            if (!_aggro.TryGetValue(instanceId, out var current))
            {
                return false;
            }

            if (_hate.TryGetValue(instanceId, out var list))
            {
                list.Remove(current.Enemy);
                GameClient next = null;
                var best = -1;
                foreach (var (enemy, hate) in list)
                {
                    if (hate.Amount > best)
                    {
                        next = enemy;
                        best = hate.Amount;
                    }
                }

                if (next is not null)
                {
                    _aggro[instanceId] = current with { Enemy = next };
                    _targetHate[instanceId] = best;
                    return true;
                }
            }

            // Nobody is left to fight: the combat ends as if the aggro had been cleared.
            ClearAggro(instanceId);
            return false;
        }
    }

    /// <summary>
    /// Drops every target pointing at a leaving client and returns the affected monsters, so a
    /// disconnected or warped player leaves nothing chasing a ghost.
    /// </summary>
    public IReadOnlyList<long> ClearAggroFor(GameClient enemy)
    {
        lock (_stateLock)
        {
            List<long> cleared = null;
            foreach (var pair in _aggro)
            {
                if (pair.Value.Enemy == enemy)
                {
                    (cleared ??= new List<long>()).Add(pair.Key);
                }
            }

            // The leaving player is no one's enemy any more, nor are their summons.
            foreach (var list in _hate.Values)
            {
                list.Remove(enemy);
            }

            foreach (var shares in _summonHate.Values)
            {
                shares.Remove(enemy);
            }

            foreach (var escaped in _escaped.Values)
            {
                escaped.Remove(enemy);
            }

            if (cleared == null)
            {
                return Array.Empty<long>();
            }

            foreach (var id in cleared)
            {
                ClearAggro(id);
            }

            return cleared;
        }
    }

    /// <summary>How much a monster hates a player, since when it last grew, and how many times that player ran off.</summary>
    private readonly record struct Hatred(int Amount, uint Since, int Escapes);

    /// <param name="LastDistance"><c>m_nLastEnemyDistance</c>, 0 when the fight starts.</param>
    private readonly record struct AggroTarget(GameClient Enemy, uint NextAttackTick,
        float HomeX, float HomeY, float LastDistance = 0f);

    private readonly record struct Movement(
        float StartX, float StartY, float DestX, float DestY, byte Speed, uint StartTick, uint EndTick,
        IReadOnlyList<(float X, float Y)> Path = null, uint[] Ends = null);

    public IReadOnlyList<long> CollectRespawns(DateTime now)
    {
        lock (_stateLock)
        {
            if (_respawnAt.Count == 0)
            {
                return Array.Empty<long>();
            }

            List<long> respawned = null;
            foreach (var pair in _respawnAt)
            {
                if (pair.Value <= now)
                {
                    (respawned ??= new List<long>()).Add(pair.Key);
                }
            }

            if (respawned == null)
            {
                return Array.Empty<long>();
            }

            foreach (var id in respawned)
            {
                _respawnAt.Remove(id);
                _currentHp.Remove(id);
                _currentMp.Remove(id);
                _damageContributions.Remove(id);
                _firstDamage.Remove(id);
                EndMovement(id);
                _nextMoveAt.Remove(id);
                _returningHome.Remove(id);
                if (_dungeonRegen.TryGetValue(id, out var period) && period > 0)
                {
                    _states.Remove(id);
                }
                else if (_roamers.TryGetValue(id, out var roamer))
                {
                    _states.Remove(id);
                    RejoinPatrol(roamer);
                }
                else if (_scriptSpawns.ContainsKey(id)) Forget(id);
            }

            return respawned;
        }
    }

    private static int NextInterval()
    {
        return Random.Shared.Next(MoveIntervalMinMs, MoveIntervalMaxMs);
    }

    /// <summary>
    /// The <c>StatResource</c> rows the loaded monsters name, in one query. A missing row leaves that
    /// monster with level and columns only, and is reported once.
    /// </summary>
    private Dictionary<int, StatBaseStats> LoadBaseStats(IReadOnlyList<MonsterResourceEntity> resources)
    {
        var result = new Dictionary<int, StatBaseStats>();
        if (_statResources is null)
        {
            return result;
        }

        var ids = new HashSet<int>();
        foreach (var resource in resources)
        {
            ids.Add(resource.StatId);
        }

        foreach (var row in _statResources.GetByIds(ids))
        {
            result[(int)row.Id] = new StatBaseStats((int)row.Id, row.Strength, row.Vitality, row.Dexterity,
                row.Agility, row.Intelligence, row.Wisdom, row.Luck);
        }

        var missing = ids.Count - result.Count;
        if (missing > 0)
        {
            _logger.Warning("{missing} of {total} monster stat ids have no StatResource row; those monsters fight on level and columns alone",
                missing, ids.Count);
        }

        return result;
    }

    private int MaxHp(long instanceId)
    {
        return TryGetInstance(instanceId, out var instance) ? instance.Hp : 1;
    }

    private (float X, float Y) Origin(long instanceId)
    {
        return TryGetInstance(instanceId, out var instance)
            ? (instance.X, instance.Y)
            : (0f, 0f);
    }

    /// <summary>A failed startup load is retried at most this often, not on every lookup.</summary>
    private static readonly TimeSpan LoadRetryInterval = TimeSpan.FromSeconds(30);

    private DateTime _nextLoadAttempt;

    private SpatialIndex<MonsterInstance> GetIndex()
    {
        if (_index != null)
        {
            return _index;
        }

        // Every sync of every player reaches here: without a floor between attempts, a database that is
        // down turned each step of each player into a monster query.
        lock (_loadLock)
        {
            if (_index == null && DateTime.UtcNow >= _nextLoadAttempt)
            {
                _nextLoadAttempt = DateTime.UtcNow + LoadRetryInterval;
                Load();
            }
        }

        return _index;
    }

    private void Load()
    {
        try
        {
            var resourceIds = new HashSet<int>(MonsterInstanceFactory.GetRequiredResourceIds(_options));
            foreach (var group in _roamingOptions.Groups)
            {
                foreach (var member in group.Members) resourceIds.Add(member.MonsterId);
            }

            foreach (var walker in _roamingOptions.Walkers) resourceIds.Add(walker.MonsterId);

            var resources = Resources(resourceIds);
            var instances = MonsterInstanceFactory.Build(_options, resources, BaseStats,
                _collision.IsEmpty ? null : _collision.IsBlocked);

            var byId = new Dictionary<long, MonsterInstance>(instances.Count);
            foreach (var instance in instances)
            {
                byId[instance.InstanceId] = instance;
            }

            _byId = byId;
            _nextInstanceId = instances.Count;
            LoadRoaming(resources);
            _index = new SpatialIndex<MonsterInstance>(instances, monster => monster.X, monster => monster.Y,
                WorldVisibility.ViewRange);

            if (_roamingGroups.Count > 0)
            {
                _logger.Information("Loaded {groups} patrols and lone walkers, {monsters} monsters", _roamingGroups.Count, _roamers.Count);
            }

            _logger.Information("Loaded {instances} monster instances from {points} spawn points and {areas} official areas ({resources} monster resources)",
                _index.Count, _options.Spawns.Count, _options.Areas.Count, resources.Count);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load monsters at startup; will retry on first access");
        }
    }
}
