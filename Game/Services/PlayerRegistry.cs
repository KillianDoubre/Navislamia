using System;
using System.Collections.Concurrent;
using System.Linq;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// The registry that resolves a handle to the session of the character wearing it, in O(1) — the
/// primitive <c>BoothWatchService</c> says it had to do without (it scans every authorised session for
/// the owner of a booth handle, <c>Game/Services/BoothWatchService.cs:155-175</c>).
/// </summary>
/// <remarks>
/// A <see cref="ConcurrentDictionary{TKey,TValue}"/> for the same reason
/// <c>NetworkService.AuthorizedGameClients</c> is one: the receiving thread of one client and the
/// world ticks of another both reach it. It is filled at world entry and emptied at world exit, so an
/// entry always describes a character that is really in the world.
/// <para>
/// Two questions, two answers. <see cref="Clients"/> and <see cref="TryResolve"/> name who stands somewhere: a warp takes
/// the player out for an instant, and the loops that show or strike by position must not meet it halfway.
/// <see cref="Online"/>, <see cref="TryResolveOnline"/> and <see cref="FindByName"/> name who is in the game, warp included:
/// messages, membership, states and commands ask them, or they miss a player who changes place just then.
/// </para>
/// </remarks>
public sealed class PlayerRegistry
{
    private readonly ConcurrentDictionary<uint, GameClient> _clients = new();
    private readonly ConcurrentDictionary<uint, GameClient> _online = new();

    // Read at every blow, spell and tick, changed at an entry, an exit or a warp: the copy is made by the change.
    private readonly System.Threading.Lock _copying = new();
    private volatile GameClient[] _clientList = Array.Empty<GameClient>();
    private volatile GameClient[] _onlineList = Array.Empty<GameClient>();

    public int Count => _clientList.Length;

    /// <summary>Every player who stands somewhere, as they were at this instant: the list never changes under its reader.</summary>
    public System.Collections.Generic.IReadOnlyCollection<GameClient> Clients => _clientList;

    /// <summary>Every player in the game, one in the middle of a warp included.</summary>
    public System.Collections.Generic.IReadOnlyCollection<GameClient> Online => _onlineList;

    private void Copy()
    {
        lock (_copying)
        {
            _clientList = _clients.Values.ToArray();
            _onlineList = _online.Values.ToArray();
        }
    }

    public bool TryResolveOnline(uint handle, out GameClient client) => _online.TryGetValue(handle, out client);

    /// <summary>The session of a character by its name, null when it is not in the game; reads the players in place.</summary>
    public GameClient FindByName(string characterName)
    {
        foreach (var (_, client) in _online)
        {
            if (string.Equals(client.ConnectionInfo.CharacterName, characterName, StringComparison.Ordinal))
            {
                return client;
            }
        }

        return null;
    }

    /// <summary>
    /// Binds <paramref name="handle"/> to <paramref name="client"/>. Returns false when the handle was
    /// already registered: the newer session replaces the older one, which happens when the same
    /// character enters the world twice — the second entry owns the handle from then on.
    /// </summary>
    public bool Register(uint handle, GameClient client)
    {
        if (handle == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(handle), "0 is not a character handle.");
        }

        if (client is null)
        {
            throw new ArgumentNullException(nameof(client));
        }

        _online[handle] = client;
        var known = _clients.ContainsKey(handle);
        _clients[handle] = client;
        Copy();
        return !known;
    }

    /// <summary>
    /// Forgets <paramref name="handle"/>, but only when it still belongs to
    /// <paramref name="client"/>: a session that leaves must never unregister the handle a newer
    /// session took over. A <paramref name="warping"/> player stands nowhere but stays <see cref="Online"/>.
    /// </summary>
    public bool Unregister(uint handle, GameClient client = null, bool warping = false)
    {
        if (!warping) Remove(_online, handle, client);
        var removed = Remove(_clients, handle, client);
        Copy();
        return removed;
    }

    private static bool Remove(ConcurrentDictionary<uint, GameClient> players, uint handle, GameClient client) =>
        client is null
            ? players.TryRemove(handle, out _)
            : players.TryRemove(new System.Collections.Generic.KeyValuePair<uint, GameClient>(handle, client));

    public bool TryResolve(uint handle, out GameClient client)
    {
        return _clients.TryGetValue(handle, out client);
    }
}
