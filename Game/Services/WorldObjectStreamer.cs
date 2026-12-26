using System;
using System.Collections.Generic;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

/// <summary>
/// The one visibility loop, shared by every kind of world object: stream what entered the client's
/// view, leave what left it, and keep the per-client handle maps in step.
/// </summary>
/// <remarks>
/// NPCs, monsters and field props had three copies of this, which is how they drifted apart — only two
/// of them maintained a handle-to-id map, and only one honoured objects that must stay visible without
/// being re-streamed. Anything the client must see goes through here.
/// </remarks>
public static class WorldObjectStreamer
{
    /// <param name="visibilityLock">Guards the client's maps; the world ticks and the client thread both
    /// reach them.</param> <param name="inRange">Finds what is inside the view. Asked under the lock: two threads may sync
    /// one client, and a list drawn before a teleport would otherwise empty the view the teleport has just filled.</param>
    /// <param name="getId">The object's stable instance id, the key of the visible set.</param> <param
    /// name="buildEnter">Builds the object's enter packet for the handle it is given.</param> <param
    /// name="handlesById">The client's visible set.</param> <param name="idsByHandle">Optional reverse
    /// map, for kinds the client can act on by handle.</param> <param name="canEnter">Whether the object
    /// may be streamed. One that may not but is already visible stays visible rather than leaving: a
    /// monster's corpse outlives its death, and its <c>TS_SC_LEAVE</c> is deferred by the combat tick so
    /// the client can play the animation.</param> <param name="onEntered">Optional follow-up, called
    /// under the same lock and with the same handle, once the object's handle is recorded. It exists so a
    /// frame that races this one cannot miss the object: a monster brings the states it already carries
    /// here.</param>
    public static void Stream<T>(
        GameClient client,
        System.Threading.Lock visibilityLock,
        Func<IReadOnlyList<T>> inRange,
        Func<T, long> getId,
        Func<T, uint, byte[]> buildEnter,
        Dictionary<long, uint> handlesById,
        Dictionary<uint, long> idsByHandle = null,
        Func<T, bool> canEnter = null,
        Action<T, uint> onEntered = null)
    {
        lock (visibilityLock)
        {
            var inView = inRange();
            var visible = new HashSet<long>(inView.Count);

            foreach (var item in inView)
            {
                var id = getId(item);

                // An object already visible stays visible whether or not it may enter, so the predicate is
                // only asked about an object that would actually be streamed.
                if (handlesById.ContainsKey(id))
                {
                    visible.Add(id);
                    continue;
                }

                if (canEnter is not null && !canEnter(item))
                {
                    continue;
                }

                visible.Add(id);

                var handle = WorldObjectHandle.Next();
                client.Connection.Send(buildEnter(item, handle));

                handlesById[id] = handle;

                if (idsByHandle is not null)
                {
                    idsByHandle[handle] = id;
                }

                // Only once the handle is recorded: a pose that races this frame finds the observer through
                // this map (GetMonsterHandle) and would send the state nowhere if the handle were not on
                // record yet.
                onEntered?.Invoke(item, handle);
            }

            DespawnMissing(client.Connection, handlesById, visible, idsByHandle);
        }
    }

    private static void DespawnMissing(Connection connection, Dictionary<long, uint> handlesById,
        HashSet<long> visible, Dictionary<uint, long> idsByHandle)
    {
        List<KeyValuePair<long, uint>> leaving = null;

        foreach (var pair in handlesById)
        {
            if (visible.Contains(pair.Key))
            {
                continue;
            }

            connection.Send(GameSpawnPackets.BuildLeave(pair.Value));
            leaving ??= new List<KeyValuePair<long, uint>>();
            leaving.Add(pair);
        }

        if (leaving is null)
        {
            return;
        }

        foreach (var pair in leaving)
        {
            handlesById.Remove(pair.Key);
            idsByHandle?.Remove(pair.Value);
        }
    }
}
