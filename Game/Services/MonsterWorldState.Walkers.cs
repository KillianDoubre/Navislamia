using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Configuration.Options;

namespace Navislamia.Game.Services;

/// <summary>
/// The monsters that follow a route alone (<c>WAY_POINT_INFO</c>, <c>StructMonster::processMove</c>): the whole route is one
/// walk, there and back or round and round, taken up again after a fight from the point they had reached. They are kept as
/// patrols of one, without the halts at the points nor the hate that is shared.
/// </summary>
public partial class MonsterWorldState
{
    /// <summary>The speed of a monster without combat stats.</summary>
    private const byte WalkerFallbackSpeed = 17;

    private sealed class LoneRoute
    {
        public MonsterWalker Source;

        /// <summary><c>m_nWayPointIdx</c>: the last point reached, counted from minus the last one on the way back.</summary>
        public int Reached;
    }

    private void AddWalker(MonsterWalker walker, byte layer, int channelId)
    {
        var before = _roamingGroups.Count;
        AddRoamingGroup(new MonsterRoamingGroup
        {
            Id = walker.Id,
            Points = walker.Points.Prepend(new MonsterRoamingPoint { X = walker.X, Y = walker.Y }).ToList(),
            Members = { new MonsterRoamingMember { MonsterId = walker.MonsterId, RespawnTicks = walker.RespawnTicks } }
        }, layer, channelId);
        if (_roamingGroups.Count > before) _roamingGroups[^1].Route = new LoneRoute { Source = walker };
    }

    private void AdvanceAlone(RoamingGroup group, uint now, IDictionary<long, MoveOrder> moves)
    {
        var (route, roamer) = (group.Route, group.Members[0]);
        var id = roamer.Instance.InstanceId;
        var points = route.Source.Points;
        if (points.Count < 2 || _respawnAt.ContainsKey(id) || _aggro.ContainsKey(id)) return;

        Track(group, id, now);
        if (IsMovingLocked(id) || (BlockedActionsLocked(id) & Combat.ActionBlock.Move) != 0) return;
        _returningHome.Remove(id);

        var last = points.Count - 1;
        if (route.Reached >= last) route.Reached = route.Source.Round ? -1 : -last;
        var end = !route.Source.Round && route.Reached < 0 ? 0 : last;
        var path = new List<(float X, float Y)>(end - route.Reached);
        for (var i = route.Reached + 1; i <= end; i++) path.Add((points[Math.Abs(i)].X, points[Math.Abs(i)].Y));

        var speed = roamer.Instance.Combat is { } combat ? MonsterMovement.SpeedByte(combat.Plain.MoveSpeed) : WalkerFallbackSpeed;
        moves[id] = BeginPathLocked(id, path, speed);
        group.Walk = _movement[id];
    }

    /// <summary><c>processWalk</c>: notes the point reached, as long as the monster is walking its route.</summary>
    private void Track(RoamingGroup group, long instanceId, uint now)
    {
        var walk = group.Walk;
        if (walk.Speed == 0 || !_movement.TryGetValue(instanceId, out var current) || current != walk) return;
        bool Ahead(uint tick) => unchecked((int)(now - tick)) < 0;
        var ahead = walk.Ends?.Count(Ahead) ?? (Ahead(walk.EndTick) ? 1 : 0);
        var route = group.Route;
        route.Reached = !route.Source.Round && route.Reached < 0 ? -ahead : route.Source.Points.Count - 1 - ahead;
    }

    /// <summary>A fight begins: the monster comes back to where it is now (<c>SetReturnPosition</c>), then walks on.</summary>
    private void LeaveRoute(Roamer roamer)
    {
        var id = roamer.Instance.InstanceId;
        Track(roamer.Group, id, ServerClock.Now);
        if (_returningHome.Contains(id)) return;
        var (x, y) = CurrentPosition(id);
        roamer.Instance = roamer.Instance with { X = x, Y = y };
    }

    /// <summary>It comes back where it first appeared, its route before it.</summary>
    private static void StartOver(Roamer roamer)
    {
        var route = roamer.Group.Route;
        route.Reached = 0;
        roamer.Group.Walk = default;
        roamer.Instance = roamer.Instance with { X = route.Source.X, Y = route.Source.Y };
    }
}
