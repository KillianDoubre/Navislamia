using System;
using System.Collections.Generic;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

public class MonsterMovementService
{
    private const int TickIntervalMs = 500;
    /// <summary>The speed of a monster without combat stats; the others walk at <c>run_speed / 7</c>.</summary>
    private const byte FallbackSpeed = 17;

    private readonly ILogger _logger = Log.ForContext<MonsterMovementService>();
    private readonly MonsterWorldState _worldState;
    private readonly NetworkService _networkService;
    private readonly IMonsterSpawnService _spawns;
    private readonly IPlayerVisibilityService _players;

    public MonsterMovementService(MonsterWorldState worldState, NetworkService networkService,
        IMonsterSpawnService spawns, IPlayerVisibilityService players)
    {
        _worldState = worldState;
        _networkService = networkService;
        _spawns = spawns;
        _players = players;
        PeriodicLoop.Start("monster-movement", TimeSpan.FromMilliseconds(TickIntervalMs), () => Tick(DateTime.UtcNow));
    }

    private void Tick(DateTime now)
    {
        if (_networkService.AuthorizedGameClients.IsEmpty)
        {
            return;
        }

        var clients = new List<GameClient>(_networkService.AuthorizedGameClients.Values);
        if (clients.Count == 0)
        {
            return;
        }

        // The patrols walk whether they are seen or not: that is how they get to a player.
        _moves.Clear();
        PeriodicLoop.Step("monster-movement", () => _worldState.AdvancePatrols(_moves));
        PeriodicLoop.Each("monster-movement", CollectVisibleMonsters(clients), id =>
        {
            if (_worldState.TryBeginWander(id, now, FallbackSpeed, out var order))
            {
                _moves[id] = order;
            }
        });

        if (_moves.Count > 0)
        {
            PeriodicLoop.Each("monster-movement", clients, client => Send(client, _moves));
        }

        PeriodicLoop.Each("monster-movement", _players.Registry.Clients, player =>
        {
            if (_worldState.PatrolsCrossedView(player.ConnectionInfo)) _spawns.Sync(player);
        });
    }

    /// <summary>Reused across ticks: the tick runs on one timer, never concurrently.</summary>
    private readonly Dictionary<long, MoveOrder> _moves = new();

    private static HashSet<long> CollectVisibleMonsters(List<GameClient> clients)
    {
        var activeIds = new HashSet<long>();

        foreach (var client in clients)
        {
            var info = client.ConnectionInfo;
            lock (info.MonsterVisibilityLock)
            {
                foreach (var id in info.SpawnedMonsters.Keys)
                {
                    activeIds.Add(id);
                }
            }
        }

        return activeIds;
    }

    /// <summary>
    /// Sends each client the moves of the monsters it sees. Each client walks whichever of its visible set
    /// and the world's moves is smaller: every client used to scan every move of the world, so the cost
    /// grew with players times moving monsters even for players far apart.
    /// </summary>
    private static void Send(GameClient client, Dictionary<long, MoveOrder> moves)
    {
        var info = client.ConnectionInfo;

        lock (info.MonsterVisibilityLock)
        {
            var spawned = info.SpawnedMonsters;
            if (spawned.Count <= moves.Count)
            {
                foreach (var (id, handle) in spawned)
                {
                    if (moves.TryGetValue(id, out var order))
                    {
                        SendMove(client, info, handle, order);
                    }
                }
            }
            else
            {
                foreach (var (id, order) in moves)
                {
                    if (spawned.TryGetValue(id, out var handle))
                    {
                        SendMove(client, info, handle, order);
                    }
                }
            }
        }
    }

    private static void SendMove(GameClient client, ConnectionInfo info, uint handle, MoveOrder order)
    {
        client.Connection.Send(MonsterMovement.Frame(handle, order.StartTick, info.Layer, order));
    }
}
