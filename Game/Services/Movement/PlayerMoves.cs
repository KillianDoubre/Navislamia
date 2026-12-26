using System;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Services.Movement;

/// <summary>
/// The moves the server imposes on a player, sent to the player and to every player who sees it — what the
/// official <c>ArcadiaServer::SetMove</c> broadcasts to the region.
/// </summary>
public static class PlayerMoves
{
    /// <summary>
    /// <c>StructCreature::onDead</c> (<c>StructCreature.cpp:5728-5737</c>): a creature that dies walking stops where it
    /// stands. Without it the client, and its observers, kept walking the dead character to its destination.
    /// </summary>
    public static void Stop(GameClient client, IPlayerVisibilityService players)
    {
        var info = client.ConnectionInfo;
        var now = ServerClock.Now;
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(info, now);
        info.BeginWalk(x, y, Array.Empty<(float X, float Y)>(), now);
        Send(client, players, GameMovePackets.BuildStopMove(info.CharacterHandle,
            now, info.Layer));
    }

    /// <summary>
    /// <c>GetValidWayPoint</c>'s correction: an obstacle on the claimed way, so the walk becomes one step back to
    /// where the server has the player (<c>vMoveInfo = { curPosFromServer }</c>).
    /// </summary>
    public static void WalkBackTo(GameClient client, IPlayerVisibilityService players, float x, float y)
    {
        var info = client.ConnectionInfo;
        var now = ServerClock.Now;
        info.BeginWalk(x, y, Array.Empty<(float X, float Y)>(), now);
        Send(client, players, GameMovePackets.BuildMove(info.CharacterHandle,
            now, info.Layer, info.MoveSpeed, x, y));
    }

    /// <summary>A walk the player did not ask for: a leg of its flight.</summary>
    public static void Run(GameClient client, IPlayerVisibilityService players, float x, float y, byte speed)
    {
        var info = client.ConnectionInfo;
        var now = ServerClock.Now;
        var (fromX, fromY) = Buffs.SkillCastRangeRules.PlayerPosition(info, now);
        info.MoveSpeed = speed;
        info.BeginWalk(fromX, fromY, new[] { (x, y) }, now);
        Send(client, players, GameMovePackets.BuildMove(info.CharacterHandle,
            now, info.Layer, speed, x, y));
    }

    /// <summary>The rest of the walk goes on at <paramref name="speed"/> (<c>SetMultipleMove</c> at the new speed).</summary>
    public static void ChangeSpeed(GameClient client, IPlayerVisibilityService players, byte speed)
    {
        var info = client.ConnectionInfo;
        var now = ServerClock.Now;
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(info, now);
        info.MoveSpeed = speed;
        var path = info.Rebase(x, y, now);
        if (path.Length == 0) return;
        Send(client, players, GameMovePackets.BuildMove(info.CharacterHandle,
            now, info.Layer, speed,
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(path.AsSpan())));
    }

    private static void Send(GameClient client, IPlayerVisibilityService players, byte[] frame)
    {
        client.Connection.Send(frame);
        if (players is null) return;
        foreach (var observer in players.Observers(client))
        {
            observer.Connection.Send(frame);
        }
    }
}
