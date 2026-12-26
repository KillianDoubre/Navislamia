using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Network;

/// <summary>
/// The one-time keys the AuthServer is checking. Its answer names an account and not the connection that asked, but it
/// answers the requests of one link in their order: the clients of an account wait in a queue, and an answer belongs to
/// the first of them. A client that leaves keeps its place until its own answer has come. Freeing it at once gave the
/// answer of the next one to somebody else, who then played an account whose key they never had; and one place per
/// account let anybody keep its owner out by asking with wrong keys.
/// </summary>
public sealed class KeyChecks
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<GameClient>> _waiting = new();
    private readonly HashSet<GameClient> _asking = new();
    private Connection _link;

    /// <summary>
    /// Sends <paramref name="request"/> for <paramref name="client"/>; false when it already waits for an answer, or when
    /// there is no link to the AuthServer.
    /// </summary>
    public bool Ask(string account, GameClient client, Connection link, byte[] request)
    {
        // Queued and sent as one: the order of the queue is the order of the answers.
        lock (_lock)
        {
            if (link is not { Connected: true }) return false;
            if (!ReferenceEquals(link, _link))
            {
                // Another link answers nothing of what the lost one was asked.
                _waiting.Clear();
                _asking.Clear();
                _link = link;
            }

            if (!_asking.Add(client)) return false;
            if (!_waiting.TryGetValue(account, out var queue)) _waiting[account] = queue = new Queue<GameClient>();
            queue.Enqueue(client);
            link.Send(request);
            return true;
        }
    }

    /// <summary>The client an answer of <paramref name="link"/> about <paramref name="account"/> belongs to, gone or not.</summary>
    public bool TryAnswer(string account, Connection link, out GameClient client)
    {
        lock (_lock)
        {
            client = null;
            if (!ReferenceEquals(link, _link) || !_waiting.TryGetValue(account, out var queue)) return false;
            client = queue.Dequeue();
            if (queue.Count == 0) _waiting.Remove(account);
            _asking.Remove(client);
            return true;
        }
    }

    /// <summary>
    /// Printable ASCII that fits <c>szAccount</c>: any other name could come back written differently from what was asked,
    /// and its answer would find nobody.
    /// </summary>
    public static bool IsAccountName(string account) =>
        account is { Length: > 0 and <= 60 } && account.All(c => c is >= ' ' and <= '~');
}
