using System;
using System.Threading;
using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Serilog;

namespace Navislamia.Game.Network.Clients;

public class Client : IDisposable
{
    private readonly ILogger _logger = Log.ForContext<Client>();

    private readonly NetworkService _networkService;

    internal readonly IActions Actions;

    public ClientType Type { get; set; }

    public Connection Connection { get; set; }

    internal ConnectionInfo ConnectionInfo { get; set; } = new();

    public string ClientTag
    {
        get
        {
            var clientTag = $"{Enum.GetName(typeof(ClientType), Type)} ";

            switch (Type)
            {
                case ClientType.Auth:
                case ClientType.Upload:
                    clientTag += "Server ";
                    break;

                case ClientType.Game:
                    clientTag += "Client ";
                    break;
                
                case ClientType.Unknown:
                    break;
                
                default:
                    throw new ArgumentOutOfRangeException();
            }

            var conn = Connection;
            clientTag += conn is not null ? $"@{conn.RemoteIp}:{conn.RemotePort}" : "@disconnected";

            return clientTag;
        }
    }

    public Client(NetworkService networkService, ClientType type)
    {
        _networkService = networkService;

        Type = type;

        Actions = Type switch
        {
            ClientType.Auth => new AuthActions(networkService),
            ClientType.Upload => new UploadActions(networkService),
            ClientType.Game => new GameActions(networkService),
            ClientType.Unknown => throw new Exception("Type not associated with any actions!"),
            _ => throw new Exception("Type not associated with any actions!")
        };
    }

    public virtual void OnDataSent(int bytesSent) { }

    public virtual void OnDisconnect() 
    {
        switch (Type) 
        {
            case ClientType.Auth:
            case ClientType.Upload:
                OnServiceDisconnected();
                break;

            case ClientType.Game:
                {
                    // A client disposed first (Dispose disconnects, and the receive completion then signals
                    // it) has nothing left to release; reading its state would throw on a pool thread.
                    if (Released)
                    {
                        break;
                    }

                    _networkService.AuthorizedGameClients.TryRemove(ConnectionInfo.AccountName, out _);

                    var logoutMsg = new Packet<TS_GA_CLIENT_LOGOUT>((ushort)AuthPackets.TS_GA_CLIENT_LOGOUT, new TS_GA_CLIENT_LOGOUT(ConnectionInfo.AccountName, (uint)ConnectionInfo.ContinuousPlayTime));

                    _networkService.AuthClient?.SendMessage(logoutMsg);

                    Dispose();
                }
                break;
            
            case ClientType.Unknown:
                break;
            
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    protected virtual void OnServiceDisconnected() { }

    public virtual void OnDataReceived(int bytesReceived) { }

    public virtual void SendMessage(IPacket msg)
    {
        Connection?.Send(msg.Data);
    }

    private int _released;

    /// <summary>The client has disconnected or been disposed: what still holds it may read it, nothing reaches the player.</summary>
    public bool Released => Volatile.Read(ref _released) != 0;

    /// <remarks>
    /// <see cref="Connection"/> and <see cref="ConnectionInfo"/> used to be set to null here. A departed player is
    /// still held by the services that outlive the session — a monster's damage ledger and last attacker, a corpse
    /// waiting for its leave, a ground item's owner — and the next tick that read one threw: the combat tick was
    /// abandoned for every player, and a monster hit by a player who left could no longer die (found by the load
    /// test). They stay; a send to the closed connection is dropped.
    /// </remarks>
    public virtual void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        Connection?.Disconnect();
    }

    internal bool IsDisposed => Volatile.Read(ref _released) != 0;
}
