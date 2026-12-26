using Navislamia.AuthServer.Protocol;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Serilog;

namespace Navislamia.AuthServer.GameServers;

/// <summary>
/// Which game server each account plays on. An account plays on one at a time: when it goes to another, the first is told
/// to disconnect it (<c>TS_AG_KICK_CLIENT</c>, 20013). A server that loses its line keeps its players, so what it holds is
/// remembered until it says a player has left, or that it does not know the account (20014).
/// </summary>
public sealed class PlayingAccounts(ILogger logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _servers = new();
    private readonly Dictionary<int, Action<byte[]>> _lines = new();

    /// <summary>The line of a game server that has registered; a new one takes the place of the one before.</summary>
    public void Attach(int server, Action<byte[]> send)
    {
        lock (_lock) _lines[server] = send;
    }

    /// <summary>The account enters <paramref name="server"/>.</summary>
    public void Enter(string account, int server)
    {
        KickElsewhere(account, server);
        lock (_lock) _servers[account] = server;
    }

    /// <summary>A player has left; what another server says of an account that has moved since changes nothing.</summary>
    public void Leave(string account, int server)
    {
        lock (_lock)
        {
            if (_servers.TryGetValue(account, out var playing) && playing == server) _servers.Remove(account);
        }
    }

    /// <summary>Disconnects the account from the server it plays on, unless that is the one it goes to.</summary>
    public void KickElsewhere(string account, int server)
    {
        int playing;
        Action<byte[]>? send;
        lock (_lock)
        {
            if (!_servers.TryGetValue(account, out playing) || playing == server) return;
            send = _lines.GetValueOrDefault(playing);
        }

        logger.Information("{account} goes to game server {server}: server {playing} is told to disconnect it", account, server, playing);
        send?.Invoke(AuthMessage.FromStruct((ushort)AuthPackets.TM_AG_KICK_CLIENT,
            new TS_AG_KICK_CLIENT { Account = account, KickType = KickType.AnotherLogin }));
    }
}
