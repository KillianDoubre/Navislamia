using System.Net.Sockets;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Network.Interfaces;

public interface INetworkService
{
    bool IsReady();
    
    void CreateAuthClient();
    void CreateUploadClient();

    /// <summary>Introduces this server to the AuthServer and to its upload server.</summary>
    void SendServerLogins();
    GameClient CreateGameClient(Socket socket, GameServices services);

    /// <summary>Takes every player out of the world and saves it. True when all were within <paramref name="patience"/>.</summary>
    System.Threading.Tasks.Task<bool> DisconnectPlayersAsync(System.TimeSpan patience);

}