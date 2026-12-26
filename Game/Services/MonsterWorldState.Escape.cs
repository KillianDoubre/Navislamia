using System;
using System.Collections.Generic;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// The players who hit and run (<c>StructMonster::AI_processAttack</c>): a monster gives one up when it is led too far, and
/// goes into a frenzy when that player comes back at it.
/// </summary>
public partial class MonsterWorldState
{
    /// <summary><c>StructState::FRENZY</c>: attack speed and move speed, +175 % at level 1 and +325 % at level 2.</summary>
    public const int FrenzyState = 4503;

    /// <summary><c>MONSTER_TRACKING_RANGE_BY_TIME</c>, 30 m: too far once the player has not struck for a while.</summary>
    private const float TrackingRangeByTime = 30 * 12;

    /// <summary>
    /// Too far whatever happens, when the gap still widens. The official <c>MONSTER_TRACKING_RANGE</c> is 50 m (600), but a
    /// monster here loses whoever leaves its sight, at 540: beyond that nobody would ever be remembered.
    /// </summary>
    private const float TrackingRange = WorldVisibility.ViewRange;

    private const uint TicksWithoutHate = 2500;
    private const int LeastHateForgotten = 100;

    /// <summary><c>updateHate</c>: a player who has earned no hate for a minute is forgotten.</summary>
    private const uint EscapeMemoryTicks = 6000;

    private readonly Dictionary<long, Dictionary<GameClient, Hatred>> _escaped = new();
    private readonly List<(long InstanceId, int Level)> _frenzies = new();

    /// <summary>
    /// Whether the monster gives up on its target, <paramref name="distance"/> away. The player is then no enemy of its
    /// any more, but it remembers.
    /// </summary>
    public bool GivesUpOn(long instanceId, GameClient enemy, float distance, bool walking, uint now)
    {
        lock (_stateLock)
        {
            if (!_aggro.TryGetValue(instanceId, out var fight) || fight.Enemy != enemy
                || !_hate.TryGetValue(instanceId, out var list) || !list.TryGetValue(enemy, out var held)
                || TryGetInstance(instanceId, out var self) && self.IsDungeonRaidMonster) return false;

            var led = walking && distance > TrackingRangeByTime && unchecked((int)(now - held.Since)) > (int)TicksWithoutHate;
            var outrun = fight.LastDistance > 0f && distance > TrackingRange && distance > fight.LastDistance;
            if (!led && !outrun)
            {
                _aggro[instanceId] = fight with { LastDistance = distance };
                return false;
            }

            var left = held.Amount - Math.Max(held.Amount / 2, LeastHateForgotten);
            if (left > 0)
            {
                if (!_escaped.TryGetValue(instanceId, out var escaped)) _escaped[instanceId] = escaped = new Dictionary<GameClient, Hatred>();
                escaped[enemy] = new Hatred(left, now, held.Escapes + 1);
            }

            return true;
        }
    }

    /// <summary>
    /// <c>addHate</c> on a tag that is not active: the hate that was left counts again, and the monster goes into a frenzy.
    /// </summary>
    private Hatred Recall(long instanceId, GameClient enemy, uint now)
    {
        if (!_escaped.TryGetValue(instanceId, out var escaped) || !escaped.Remove(enemy, out var held)) return default;
        if (escaped.Count == 0) _escaped.Remove(instanceId);
        if (unchecked((int)(now - held.Since)) > (int)EscapeMemoryTicks) return default;
        _frenzies.Add((instanceId, held.Escapes == 1 ? 1 : 2));
        return held;
    }

    /// <summary>3 s the first time, 5 s from the second on.</summary>
    public static uint FrenzyTicks(int level) => level == 1 ? 300u : 500u;

    /// <summary>The monsters that went into a frenzy since the last call, for the AI tick to put the state on.</summary>
    public IReadOnlyList<(long InstanceId, int Level)> TakeFrenzies()
    {
        lock (_stateLock)
        {
            if (_frenzies.Count == 0) return Array.Empty<(long, int)>();
            var frenzies = _frenzies.ToArray();
            _frenzies.Clear();
            return frenzies;
        }
    }

    private Dictionary<GameClient, Hatred> HateList(long instanceId)
    {
        if (!_hate.TryGetValue(instanceId, out var list)) _hate[instanceId] = list = new Dictionary<GameClient, Hatred>();
        return list;
    }
}
