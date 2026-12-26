using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Guilds;

namespace Navislamia.Game.Network;

public class NetworkService : INetworkService
{
    private readonly ILogger<NetworkService> _logger;
    public readonly NetworkOptions NetworkOptions;
    public readonly ServerOptions ServerOptions;

    /// <summary>What the two lines to the AuthServer answer to.</summary>
    public readonly SecurityNoService SecurityNoService;
    public readonly GuildUploadRelay GuildUploads;

    public AuthClient AuthClient { get; set; }
    public UploadClient UploadClient { get; set; }

    /// <summary>The clients whose one-time key the AuthServer is checking.</summary>
    public KeyChecks KeyChecks { get; } = new();

    public ConcurrentDictionary<string, GameClient> AuthorizedGameClients { get; set; } = new();

    public NetworkService(ILogger<NetworkService> logger, IOptions<NetworkOptions> networkOptions, IOptions<ServerOptions> serverOptions,
        SecurityNoService securityNoService, GuildUploadRelay guildUploads)
    {
        _logger = logger;
        NetworkOptions = networkOptions.Value;
        ServerOptions = serverOptions.Value;
        _guard = new ConnectionGuard(NetworkOptions.MaxPendingPerAddress, TimeSpan.FromSeconds(NetworkOptions.LoginDelaySeconds));
        SecurityNoService = securityNoService;
        securityNoService.SendToAuth = frame =>
        {
            if (AuthClient?.Ready != true || AuthClient.Connection?.Connected != true) return false;
            AuthClient.Connection.SendSensitive(frame);
            return true;
        };
        GuildUploads = guildUploads;
        guildUploads.IsReady = () => UploadClient?.Ready == true;
        guildUploads.Send = frame => UploadClient.Connection.Send(frame);
    }

    public bool IsReady()
    {
        return AuthClient?.Ready == true && UploadClient?.Ready == true;
    }

    public void SendServerLogins()
    {
        AuthClient.SendServerLogin();
        UploadClient.SendServerLogin();
    }

    public void CreateAuthClient()
    {
        if (AuthClient != null)
        {
            _logger.LogWarning("AuthClient already exists. Skipping creation");
            return;
        }

        AuthClient = new AuthClient(this);
    }

    public void CreateUploadClient()
    {
        if (UploadClient != null)
        {
            _logger.LogWarning("Client already exists. Skipping creation");
            return;
        }

        UploadClient = new UploadClient(this);
    }

    private readonly ConnectionGuard _guard;

    /// <summary>The client of a new connection, or null when its address holds too many that never logged in.</summary>
    public GameClient CreateGameClient(Socket socket, GameServices services)
    {
        var client = new GameClient(socket, this, services);
        if (!client.TryEnter(_guard)) return null;

        client.CreateClientConnection();

        return client;
    }

    /// <summary>How many characters are saved at once while the server stops: a third of the connections of the database.</summary>
    private const int ExitsAtOnce = 32;

    public async Task<bool> DisconnectPlayersAsync(TimeSpan patience)
    {
        using var giveUp = new System.Threading.CancellationTokenSource(patience);
        var clients = AuthorizedGameClients.Values.ToArray();
        try
        {
            await Parallel.ForEachAsync(clients,
                new ParallelOptions { MaxDegreeOfParallelism = ExitsAtOnce, CancellationToken = giveUp.Token },
                async (client, cancellation) =>
                {
                    try
                    {
                        await client.LeaveForShutdownAsync().WaitAsync(cancellation);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        _logger.LogError(exception, "Could not take {ClientTag} out of the world", client.ClientTag);
                    }
                });
            return true;
        }
        catch (OperationCanceledException)
        {
            // A database that is down holds every save longer than the server may wait.
            foreach (var client in clients) client.RescueUnsaved();
            return false;
        }
    }
}
