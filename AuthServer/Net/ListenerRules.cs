using System.Net;
using System.Threading.Tasks;
using Navislamia.Game.Network;

namespace Navislamia.AuthServer.Net;

/// <summary>What one connection says and whether it has proved who it is.</summary>
public interface IPacketSession
{
    /// <summary>A client whose password was right, a game server that has registered.</summary>
    bool LoggedIn { get; }

    Task<byte[]?> DispatchAsync(byte[] packet);
}

/// <summary>A session that also speaks without being asked.</summary>
public interface IPushSession
{
    /// <summary>Queues a frame on the connection.</summary>
    Action<byte[]>? Push { get; set; }
}

/// <summary>Who may connect to a listener, for how long without logging in, and how fast it may talk.</summary>
/// <param name="Accepts">The addresses let in; null for everybody.</param>
/// <param name="Guard">Limits the connections that have not logged in; null for no limit.</param>
/// <param name="FramesPerSecond">See <see cref="FrameBudget"/>; 0 for no limit.</param>
public sealed record ListenerRules(Func<IPAddress, bool>? Accepts = null, ConnectionGuard? Guard = null, int FramesPerSecond = 0)
{
    /// <summary>
    /// This machine and the addresses of a comma separated list: the line of the game servers. It carries no password, so whoever
    /// reached it could announce a game server of its own to the players.
    /// </summary>
    public static Func<IPAddress, bool> OnlyFrom(string addresses)
    {
        var allowed = addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(a => ConnectionGuard.Normalize(IPAddress.Parse(a))).ToHashSet();
        return address => IPAddress.IsLoopback(ConnectionGuard.Normalize(address)) || allowed.Contains(ConnectionGuard.Normalize(address));
    }
}
