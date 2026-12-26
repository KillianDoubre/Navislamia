using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// The patrols (<c>StructRoamer</c>): monsters that walk from point to point in formation, stop together when one of them
/// fights, share its enemy, and set off again once everybody is back in place.
/// </summary>
public partial class MonsterWorldState
{
    /// <summary><c>GameRule::ROAMING_ROATING_MOVE_SPEED_RATE</c>: the formation turns at a corner faster than it walks.</summary>
    private const float TurnSpeedRate = 1.5f;

    private const int SharesFirst = 2, SharesAll = 4;

    /// <summary>A member closer than this to its place is in its place.</summary>
    private const float InPlace = 1f;

    /// <summary>What a frightened or pushed member may stand beyond its chase range.</summary>
    private const float StrayMargin = 400f;

    private readonly MonsterRoamingOptions _roamingOptions;
    private readonly Dictionary<long, Roamer> _roamers = new();
    private readonly List<RoamingGroup> _roamingGroups = new();
    private readonly List<RoamingGroup> _pausing = new();
    private Dictionary<int, MonsterInstance> _roamingTemplates = new();

    private enum RoamingPhase { Walking, Turning, Paused }

    private sealed class Roamer
    {
        public MonsterInstance Instance;
        public RoamingGroup Group;
        public MonsterRoamingMember Member;
    }

    private sealed class RoamingGroup
    {
        public MonsterRoamingGroup Source;
        public byte Layer;
        public int ChannelId;
        public Roamer[] Members;
        public Movement Walk;
        public float Face;
        public int Point;
        public bool Backward;
        public RoamingPhase Phase;

        /// <summary>The route of a monster that walks alone; null for a patrol.</summary>
        public LoneRoute Route;

        /// <summary>The deaths the running respawn delay was started for (<c>m_nLastRegenCount</c>).</summary>
        public int KnownDead;
        public uint? RespawnAt;

        // The members never stand further from the route than their chase range.
        public float MinX, MinY, MaxX, MaxY;
    }

    private void LoadRoaming(IReadOnlyList<MonsterResourceEntity> resources)
    {
        lock (_stateLock)
        {
            _roamingGroups.Clear();
            _roamers.Clear();
            _roamingTemplates = MonsterInstanceFactory.Build(
                    _roamingOptions.Groups.SelectMany(group => group.Members).Select(member => member.MonsterId)
                        .Concat(_roamingOptions.Walkers.Select(walker => walker.MonsterId)).Distinct()
                        .Select(id => new MonsterSpawnPoint { MonsterId = id, Count = 1 }),
                    resources, BaseStats,
                    useSecondaryRewards: _options.UseSecondaryRewards)
                .ToDictionary(instance => instance.MonsterId);
            foreach (var source in _roamingOptions.Groups) AddRoamingGroup(source, 0, 0);
            foreach (var walker in _roamingOptions.Walkers) AddWalker(walker, 0, 0);
        }
    }

    private void AddRoamingGroup(MonsterRoamingGroup source, byte layer, int channelId)
    {
        if (source.Points.Count == 0) return;
        var start = source.Points[0];
        var group = new RoamingGroup { Source = source, Layer = layer, ChannelId = channelId };
        if (source.Points.Count > 1) group.Face = Toward(start.X, start.Y, source.Points[1], 0f);
        group.Walk = Standing(start.X, start.Y, ServerClock.Now);

        var members = new List<Roamer>(source.Members.Count);
        var reach = 0f;
        foreach (var member in source.Members)
        {
            if (!_roamingTemplates.TryGetValue(member.MonsterId, out var template)) continue;
            var (x, y) = PlaceOf(start.X, start.Y, group.Face, member);
            var roamer = new Roamer
            {
                Group = group, Member = member,
                Instance = template with { InstanceId = _nextInstanceId++, X = x, Y = y, Layer = layer }
            };
            members.Add(roamer);
            reach = Math.Max(reach, MonsterAiRules.ScaledChaseRange(template.ChaseRange) + member.Distance);
        }

        if (members.Count == 0) return;
        group.Members = members.ToArray();
        foreach (var roamer in members) _roamers.Add(roamer.Instance.InstanceId, roamer);
        reach += StrayMargin;
        group.MinX = source.Points.Min(point => point.X) - reach;
        group.MinY = source.Points.Min(point => point.Y) - reach;
        group.MaxX = source.Points.Max(point => point.X) + reach;
        group.MaxY = source.Points.Max(point => point.Y) + reach;
        _roamingGroups.Add(group);
    }

    /// <summary><c>RegisterRoamingInfo</c>: every layer of a channel has its own patrols.</summary>
    private int CloneRoamingGroups(int channelId, byte layer, float minX, float minY, float maxX, float maxY)
    {
        var before = _roamers.Count;
        foreach (var source in _roamingOptions.Groups)
        {
            if (source.Points.Count > 0 && source.Points[0] is var start && start.X >= minX && start.X <= maxX
                && start.Y >= minY && start.Y <= maxY)
            {
                AddRoamingGroup(source, layer, channelId);
            }
        }

        foreach (var walker in _roamingOptions.Walkers)
        {
            if (walker.X >= minX && walker.X <= maxX && walker.Y >= minY && walker.Y <= maxY) AddWalker(walker, layer, channelId);
        }

        return _roamers.Count - before;
    }

    private void RemoveRoamingGroups(int channelId, byte layer)
    {
        foreach (var group in _roamingGroups.FindAll(g => g.ChannelId == channelId && g.Layer == layer))
        {
            _roamingGroups.Remove(group);
            _pausing.Remove(group);
            foreach (var roamer in group.Members)
            {
                _roamers.Remove(roamer.Instance.InstanceId);
                Forget(roamer.Instance.InstanceId);
            }
        }
    }

    /// <summary>The members standing in range now, or null when there are none. The state lock is held.</summary>
    private List<MonsterInstance> RoamersWithin(float x, float y, float range, byte? layer, uint now)
    {
        List<MonsterInstance> result = null;
        foreach (var group in _roamingGroups)
        {
            if (!MayStandNear(group, x, y, range, layer)) continue;
            foreach (var roamer in group.Members)
            {
                var (mx, my) = PositionOf(roamer, now);
                if (CombatRange.Distance(x, y, mx, my) <= range) (result ??= new List<MonsterInstance>()).Add(roamer.Instance);
            }
        }

        return result;
    }

    private static bool MayStandNear(RoamingGroup group, float x, float y, float range, byte? layer) =>
        (layer is null || group.Layer == layer) && x + range >= group.MinX && x - range <= group.MaxX
        && y + range >= group.MinY && y - range <= group.MaxY;

    private (float X, float Y) PositionOf(Roamer roamer, uint now) =>
        _movement.TryGetValue(roamer.Instance.InstanceId, out var move) ? PositionOf(move, now) : (roamer.Instance.X, roamer.Instance.Y);

    /// <summary>
    /// Whether a patrol walked in or out of a player's view: a player who stands still asks for nothing, so somebody has to
    /// notice for them.
    /// </summary>
    public bool PatrolsCrossedView(ConnectionInfo info)
    {
        lock (info.MonsterVisibilityLock)
        {
            lock (_stateLock)
            {
                var now = ServerClock.Now;
                foreach (var group in _roamingGroups)
                {
                    if (!MayStandNear(group, info.X, info.Y, WorldVisibility.ViewRange, info.Layer)) continue;
                    foreach (var roamer in group.Members)
                    {
                        var id = roamer.Instance.InstanceId;
                        var (x, y) = PositionOf(roamer, now);
                        var inView = CombatRange.Distance(info.X, info.Y, x, y) <= WorldVisibility.ViewRange;
                        var known = info.SpawnedMonsters.ContainsKey(id);
                        if (inView != known && (known || !_respawnAt.ContainsKey(id))) return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <c>StructRoamer::onProcess</c>: brings back the dead that are due and takes every patrol that has arrived one step
    /// further. The walks that begin are added to <paramref name="moves"/>.
    /// </summary>
    public void AdvancePatrols(IDictionary<long, MoveOrder> moves)
    {
        lock (_stateLock)
        {
            var now = ServerClock.Now;
            foreach (var group in _roamingGroups)
            {
                if (group.Route is null) Advance(group, now, moves);
                else AdvanceAlone(group, now, moves);
            }
        }
    }

    private void Advance(RoamingGroup group, uint now, IDictionary<long, MoveOrder> moves)
    {
        if (group.Phase == RoamingPhase.Walking && group.RespawnAt is { } due && unchecked((int)(now - due)) >= 0)
        {
            group.RespawnAt = null;
            group.KnownDead = 0;
            foreach (var roamer in group.Members)
            {
                if (_respawnAt.ContainsKey(roamer.Instance.InstanceId)) _respawnAt[roamer.Instance.InstanceId] = DateTime.MinValue;
            }
        }

        if (unchecked((int)(now - group.Walk.EndTick)) < 0) return;
        foreach (var roamer in group.Members)
        {
            var id = roamer.Instance.InstanceId;
            if (_respawnAt.ContainsKey(id)) continue;
            if (_aggro.ContainsKey(id) || IsMovingLocked(id)
                || (BlockedActionsLocked(id) & Combat.ActionBlock.Move) != 0) return;
        }

        var (x, y) = PositionOf(group.Walk, now);
        if (Form(group, x, y, group.Source.Speed, moves)) return;

        var points = group.Source.Points;
        if (group.Phase == RoamingPhase.Walking && points.Count > 1)
        {
            group.Face = Toward(x, y, points[Next(group).Point], group.Face);
            Form(group, x, y, (byte)Math.Min(byte.MaxValue, group.Source.Speed * TurnSpeedRate), moves);
            group.Phase = RoamingPhase.Turning;
            return;
        }

        if (group.Phase == RoamingPhase.Turning) (group.Point, group.Backward) = Next(group);
        SetOff(group, x, y, now, moves);
    }

    /// <summary>The patrol walks to its current point, its survivors healed and its dead counted.</summary>
    private void SetOff(RoamingGroup group, float x, float y, uint now, IDictionary<long, MoveOrder> moves)
    {
        var target = group.Source.Points[group.Point];
        group.Face = Toward(x, y, target, group.Face);
        group.Walk = new Movement(x, y, target.X, target.Y, group.Source.Speed, now,
            MonsterMovement.EndTick(now, CombatRange.Distance(x, y, target.X, target.Y), group.Source.Speed));
        group.Phase = RoamingPhase.Walking;

        var dead = 0;
        foreach (var roamer in group.Members)
        {
            var id = roamer.Instance.InstanceId;
            if (_respawnAt.ContainsKey(id)) dead++;
            else if (group.Source.HealsOnReturn && group.Source.RespawnTicks > 0)
            {
                _currentHp.Remove(id);
                _currentMp.Remove(id);
            }
        }

        Form(group, target.X, target.Y, group.Source.Speed, moves);

        // The delay runs from the last death noticed: the whole group comes back at once.
        if (group.Source.RespawnTicks > 0 && dead != group.KnownDead)
        {
            group.KnownDead = dead;
            group.RespawnAt = unchecked(now + group.Source.RespawnTicks);
        }
    }

    /// <summary>Sends every living member that is not in its place around (x, y) there. False when all of them are.</summary>
    private bool Form(RoamingGroup group, float x, float y, byte speed, IDictionary<long, MoveOrder> moves)
    {
        var moved = false;
        foreach (var roamer in group.Members)
        {
            var id = roamer.Instance.InstanceId;
            if (_respawnAt.ContainsKey(id)) continue;
            var (px, py) = PlaceOf(x, y, group.Face, roamer.Member);
            var (mx, my) = CurrentPosition(id);
            if (CombatRange.Distance(mx, my, px, py) <= InPlace) continue;
            _returningHome.Remove(id);
            moves[id] = BeginMoveLocked(id, px, py, speed);
            moved = true;
        }

        return moved;
    }

    /// <summary><c>proceedRoamingTargetIndex</c>: the next point, and whether the patrol then walks back.</summary>
    private static (int Point, bool Backward) Next(RoamingGroup group)
    {
        var last = group.Source.Points.Count - 1;
        if (last <= 0) return (0, false);
        if (!group.Backward)
        {
            if (group.Point < last) return (group.Point + 1, false);
            return group.Source.Round ? (0, false) : (last - 1, true);
        }

        return group.Point == 0 ? (1, false) : (group.Point - 1, true);
    }

    private static float Toward(float x, float y, MonsterRoamingPoint point, float otherwise) =>
        point.X == x && point.Y == y ? otherwise : MathF.Atan2(point.Y - y, point.X - x);

    /// <summary><c>getCurrentRespawnObjectPosition</c>.</summary>
    private static (float X, float Y) PlaceOf(float x, float y, float face, MonsterRoamingMember member)
    {
        var angle = face + member.Angle * MathF.PI / 180f;
        return (x - MathF.Cos(angle) * member.Distance, y - MathF.Sin(angle) * member.Distance);
    }

    private static Movement Standing(float x, float y, uint now) => new(x, y, x, y, 0, now, now);

    /// <summary>
    /// A member enters a fight (<c>StructMonster::onProcess</c>): its patrol stops, and unless each one fights for itself
    /// the others take the same enemy.
    /// </summary>
    private void EngagePatrol(long instanceId, GameClient enemy, uint summonHandle)
    {
        if (_aggro.ContainsKey(instanceId) || !_roamers.TryGetValue(instanceId, out var roamer)
            || roamer.Group.Phase == RoamingPhase.Paused) return;
        if (roamer.Group.Route is not null)
        {
            LeaveRoute(roamer);
            return;
        }

        roamer.Group.Phase = RoamingPhase.Paused;
        _pausing.Add(roamer.Group);
        if ((roamer.Group.Source.HateType & (SharesFirst | SharesAll)) != 0) ShareHate(roamer, enemy, summonHandle, 1);
    }

    /// <summary>
    /// <c>StructMonster::AddHate</c>: a member of a patrol never calls its kin, but a patrol that shares everything gives
    /// each of its members the hate one of them earned. True when the monster belongs to a patrol.
    /// </summary>
    private bool ShareWithPatrol(long instanceId, GameClient enemy, uint summonHandle, int amount)
    {
        lock (_stateLock)
        {
            if (!_roamers.TryGetValue(instanceId, out var roamer) || roamer.Group.Route is not null) return false;
            if (enemy is not null && amount > 0 && (roamer.Group.Source.HateType & SharesAll) != 0
                && !_respawnAt.ContainsKey(instanceId)) ShareHate(roamer, enemy, summonHandle, amount);
            return true;
        }
    }

    private void ShareHate(Roamer source, GameClient enemy, uint summonHandle, int amount)
    {
        foreach (var other in source.Group.Members)
        {
            if (ReferenceEquals(other, source)) continue;
            if (summonHandle == 0) AddHateAlone(other.Instance.InstanceId, enemy, amount);
            else AddSummonHateAlone(other.Instance.InstanceId, enemy, summonHandle, amount);
        }
    }

    /// <summary>
    /// <c>PauseRoaming</c>: the patrols a fight stopped since the last call. Each member's place becomes where it returns
    /// to, and those that do not fight are returned, stopped where they stand.
    /// </summary>
    public IReadOnlyList<long> StopPausedPatrols()
    {
        lock (_stateLock)
        {
            if (_pausing.Count == 0) return Array.Empty<long>();
            var stopped = new List<long>();
            var now = ServerClock.Now;
            foreach (var group in _pausing)
            {
                var (x, y) = PositionOf(group.Walk, now);
                group.Walk = Standing(x, y, now);
                foreach (var roamer in group.Members)
                {
                    var id = roamer.Instance.InstanceId;
                    var (px, py) = PlaceOf(x, y, group.Face, roamer.Member);
                    var (mx, my) = CurrentPosition(id);
                    if (!_movement.ContainsKey(id)) SetMovement(id, Standing(mx, my, now));
                    roamer.Instance = roamer.Instance with { X = px, Y = py };
                    if (_respawnAt.ContainsKey(id)) continue;
                    if (_aggro.TryGetValue(id, out var fight))
                    {
                        // One that fights is stopped by its own swing or chase.
                        _aggro[id] = fight with { HomeX = px, HomeY = py };
                    }
                    else if (IsMovingLocked(id))
                    {
                        SetMovement(id, Standing(mx, my, now));
                        stopped.Add(id);
                    }
                }
            }

            _pausing.Clear();
            return stopped;
        }
    }

    /// <summary><c>onMonsterDelete</c>: with its whole patrol, after its own delay, or never.</summary>
    private static DateTime RoamerReturnsAt(Roamer roamer) =>
        roamer.Group.Source.RespawnTicks > 0 || roamer.Member.RespawnTicks == 0
            ? DateTime.MaxValue
            : DateTime.UtcNow.AddSeconds(roamer.Member.RespawnTicks / (double)ServerClock.TicksPerSecond);

    /// <summary>A member comes back in its place, wherever its patrol has got to, and walks along.</summary>
    private void RejoinPatrol(Roamer roamer)
    {
        var now = ServerClock.Now;
        var group = roamer.Group;
        if (group.Route is not null)
        {
            StartOver(roamer);
            return;
        }

        var (x, y) = PositionOf(group.Walk, now);
        var (px, py) = PlaceOf(x, y, group.Face, roamer.Member);
        roamer.Instance = roamer.Instance with { X = px, Y = py };
        if (unchecked((int)(now - group.Walk.EndTick)) >= 0) return;
        var (toX, toY) = PlaceOf(group.Walk.DestX, group.Walk.DestY, group.Face, roamer.Member);
        SetMovement(roamer.Instance.InstanceId, new Movement(px, py, toX, toY, group.Walk.Speed, now, group.Walk.EndTick));
    }

    /// <summary>What is left of a monster's walk, for a player who comes to see it: <c>SendEnterMsg</c> ends with it.</summary>
    public MoveOrder? RemainingWalk(long instanceId)
    {
        lock (_stateLock)
        {
            var now = ServerClock.Now;
            if (!_movement.TryGetValue(instanceId, out var move) || move.Speed == 0
                || unchecked((int)(now - move.EndTick)) >= 0) return null;
            if (move.Path is null) return new MoveOrder(move.DestX, move.DestY, move.Speed, now);
            var next = Array.FindIndex(move.Ends, end => unchecked((int)(now - end)) < 0);
            return new MoveOrder(move.DestX, move.DestY, move.Speed, now, move.Path.Skip(next).ToArray());
        }
    }
}
