using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Options;

using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Maps;
using Navislamia.Game.Scripting;
using Microsoft.Extensions.Logging;
using System.Net.Sockets;
using System.Net;
using System.Threading.Tasks;
using Navislamia.Game.Network.Interfaces;

namespace Navislamia.Game;

public class GameModule : IGameModule
{
    private Socket _clientListener;

    private readonly INetworkService _networkService;
    private readonly GameServices _services;
    private readonly IScriptService _scriptService;
    private readonly IMapService _mapService;
    private readonly ScriptOptions _scriptOptions;
    private readonly MapOptions _mapOptions;
    private readonly ServerOptions _serverOptions;
    private readonly NetworkOptions _networkOptions;

    private readonly ILogger<GameModule> _logger;

    public GameModule(IOptions<ScriptOptions> scriptOptions, IOptions<MapOptions> mapOptions, 
        IOptions<ServerOptions> serverOptions, IOptions<NetworkOptions> networkOptions, ILogger<GameModule> logger,
        INetworkService networkService, GameServices services, IScriptService scriptService, IMapService mapService)
    {
        _scriptOptions = scriptOptions.Value;
        _mapOptions = mapOptions.Value;
        _serverOptions = serverOptions.Value;
        _networkOptions = networkOptions.Value;

        _logger = logger;

        _networkService = networkService;
        _services = services;
        _scriptService = scriptService;
        _mapService = mapService;
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        LoadScripts();
        LoadMaps();
        await StartNetworkAsync(cancellation);
    }

    private void LoadMaps()
    {
        // The polygons that block the way are loaded apart, by WorldCollision, whatever this flag says.
        if (_mapOptions.SkipLoading)
        {
            _logger.LogWarning("Map loading disabled (Map:SkipLoading): no locations and no event areas");
            return;
        }

        _mapService.Start(Path.Combine(Directory.GetCurrentDirectory(), "Maps"));
    }

    private void LoadScripts()
    {
        if (OfficialScripts.Missing.Count > 0)
            _logger.LogWarning("Built without the official scripts ({Missing}): some NPCs, guild dialogues, quests, event areas and "
                               + "monsters do less. README.md, Official scripts, tells how to add them", string.Join(", ", OfficialScripts.Missing));

        if (_scriptOptions.SkipLoading)
        {
            _logger.LogWarning("Script loading disabled (Script:SkipLoading)");
            return;
        }

        _scriptService.Start();
    }

    public async Task StopAsync(TimeSpan patience)
    {
        // The accept loop ends with its socket.
        _clientListener?.Dispose();
        if (!await _networkService.DisconnectPlayersAsync(patience))
            _logger.LogError("Some players were not saved within {Seconds} s", patience.TotalSeconds);
    }

    /// <summary>How long the AuthServer and the upload server have to answer the registration.</summary>
    private static readonly TimeSpan RegistrationDelay = TimeSpan.FromSeconds(30);

    private async Task StartNetworkAsync(CancellationToken cancellation)
    {
        ConnectToAuth();
        ConnectToUpload();
        _networkService.SendServerLogins();

        var waited = Stopwatch.StartNew();
        while (!_networkService.IsReady())
        {
            if (waited.Elapsed > RegistrationDelay)
                throw new TimeoutException($"The AuthServer or its upload server did not accept this server within {RegistrationDelay.TotalSeconds} s");
            await Task.Delay(50, cancellation);
        }

        ListenForClients();
    }

    private void ConnectToAuth()
    {
        try
        {
            _networkService.CreateAuthClient();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to the auth server!");
            throw;
        }

        _logger.LogDebug("Connected to Auth server successfully!");
    }

    private void ConnectToUpload()
    {
        try
        {
            _networkService.CreateUploadClient();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to the upload server!");
            throw;
        }

        _logger.LogDebug("Connected to Upload server successfully!");
    }

    private void ListenForClients()
    {
        var address = string.IsNullOrWhiteSpace(_networkOptions.Game.ListenIp) ? _networkOptions.Game.Ip : _networkOptions.Game.ListenIp;
        var port = _networkOptions.Game.Port;
        var backlog = _networkOptions.Backlog;

        if (!IPAddress.TryParse(address, out var addr))
        {
            throw new InvalidOperationException($"Network:Game:Ip or ListenIp is not an address: {address}");
        }

        var clientListenerEndPoint = new IPEndPoint(addr, port);
        _clientListener = new Socket(clientListenerEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _clientListener.Bind(clientListenerEndPoint);
        _clientListener.Listen(backlog);

        _logger.LogInformation("Listening for clients on {address}:{port}, announced as {announced}", address, port, _networkOptions.Game.Ip);

        Task.Run(AcceptClients);
    }

    /// <summary>
    /// Accepts clients for the life of the server. One failed accept or one client that fails to set up is
    /// logged and skipped: this used to be <c>async void</c> with no guard, so either exception terminated
    /// the process, and the accept loop with it.
    /// </summary>
    private async Task AcceptClients()
    {
        while (true)
        {
            Socket clientSocket = null;
            try
            {
                clientSocket = await _clientListener.AcceptAsync();
                clientSocket.NoDelay = true;

                var client = _networkService.CreateGameClient(clientSocket, _services);
                if (client is null)
                {
                    _logger.LogWarning("Too many connections of {address} have not logged in: another is refused", clientSocket.RemoteEndPoint);
                    clientSocket.Dispose();
                    continue;
                }

                _logger.LogDebug("Client connected {clientTag}", client.ClientTag);
            }
            catch (Exception exception) when (clientSocket is null && exception is ObjectDisposedException
                                              or SocketException { SocketErrorCode: SocketError.OperationAborted })
            {
                // The server stops listening.
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Could not accept a client");
                clientSocket?.Dispose();
                // Out of handles, every accept fails at once: without a pause the loop takes a core and fills the log.
                await Task.Delay(100);
            }
        }
    }
}