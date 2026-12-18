using System;
using System.IO;
using Microsoft.Extensions.Options;

using Navislamia.Configuration.Options;
using Navislamia.Game.Network;
using Navislamia.Game.Maps;
using Navislamia.Game.Scripting;
using Navislamia.Game.Services;
using Microsoft.Extensions.Logging;
using Navislamia.Game.Network.Packets;
using System.Net.Sockets;
using System.Net;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Navislamia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Upload;

namespace Navislamia.Game;

public class GameModule : IGameModule
{
    private Socket _clientListener;

    private readonly INetworkService _networkService;
    private readonly IScriptService _scriptService;
    private readonly IMapService _mapService;
    private readonly ScriptOptions _scriptOptions;
    private readonly MapOptions _mapOptions;
    private readonly ServerOptions _serverOptions;
    private readonly NetworkOptions _networkOptions;

    private readonly IWorldRepository _worldRepository;
    private readonly ICharacterService _characterService;
    private readonly WorldEntity _worldEntity;

    private readonly ILogger<GameModule> _logger;

    public GameModule(IOptions<ScriptOptions> scriptOptions, IOptions<MapOptions> mapOptions, 
        IOptions<ServerOptions> serverOptions, IOptions<NetworkOptions> networkOptions, ILogger<GameModule> logger,
        INetworkService networkService, IScriptService scriptService, IMapService mapService, 
        IWorldRepository worldRepository, ICharacterService characterService)
    {
        _scriptOptions = scriptOptions.Value;
        _mapOptions = mapOptions.Value;
        _serverOptions = serverOptions.Value;
        _networkOptions = networkOptions.Value;
        _worldRepository = worldRepository;
        _characterService = characterService;

        _logger = logger;

        _worldEntity = worldRepository.LoadWorldIntoMemory();

        _networkService = networkService;
        _scriptService = scriptService;
        _mapService = mapService;
    }

    public void Start()
    {
        LoadScripts();
        LoadMaps();
        StartNetwork();
    }

    private void LoadMaps()
    {
        // The flag used to be read backwards (true loaded, false skipped) and the warning was logged either
        // way; it was harmless only because no Maps directory existed. The blocking polygons the monsters
        // walk around are loaded apart, by WorldCollision, whatever this flag says.
        if (_mapOptions.SkipLoading)
        {
            _logger.LogWarning("Map loading disabled (Map:SkipLoading): no locations and no event areas");
            return;
        }

        _mapService.Start($"{Directory.GetCurrentDirectory()}\\Maps");
    }

    private void LoadScripts()
    {
        if (!_scriptOptions.SkipLoading)
        {
            _scriptService.Start();
        }
        
        _logger.LogWarning("Script loading disabled!");
    }

    private void StartNetwork()
    {
        ConnectToAuth();
        ConnectToUpload();
        SendGsInfoToAuth();
        SendInfoToUpload();

        var maxTime = DateTime.UtcNow.AddSeconds(30);

        while (!_networkService.IsReady())
        {
            if (DateTime.UtcNow < maxTime)
            {
                System.Threading.Thread.Sleep(50);
                continue;
            }

            _logger.LogError("Network service timed out!");

            return;
        }

        ListenForClients();
    }

    private void ConnectToAuth() // TODO: exceptions need to write the ex message and stack trace
    {
        try
        {
            _networkService.CreateAuthClient();
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to connect to the auth server! {exception}", ex);
            throw new Exception();

        }

        _logger.LogDebug("Connected to Auth server successfully!");

    }

    private void SendGsInfoToAuth()
    {
        try
        {
            var index = _serverOptions.Index;
            var name = _serverOptions.Name;
            var screenshotUrl = _serverOptions.ScreenshotUrl;
            var isAdultServer = _serverOptions.IsAdultServer;
            var ip = _networkOptions.Game.Ip;
            var port = _networkOptions.Game.Port;

            var msg = new Packet<TS_GA_LOGIN>((ushort)AuthPackets.TS_GA_LOGIN, new(index, name, screenshotUrl, (byte)isAdultServer, ip, port));
            _networkService.SendMessageToAuth(msg);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to send Game server info to the Auth Server! {exception}", ex);
            throw new Exception("Failed sending message to Authservice");
        };
    }

    private void ConnectToUpload()
    {
        try
        {
            _networkService.CreateUploadClient();
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to connect to the upload server! {exception}", ex);
            throw new Exception();
        }

        _logger.LogDebug("Connected to Upload server successfully!"); ;
    }

    private void SendInfoToUpload()
    {
        try
        {
            var serverName = _serverOptions.Name;

            var msg = new Packet<TS_SU_LOGIN>((ushort)UploadPackets.TS_SU_LOGIN, new TS_SU_LOGIN(serverName));

            _networkService.SendMessageToUpload(msg);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to send Game server info to the Upload Server! {exception}", ex);
            throw new Exception("Failed sending message to Upload Server");
        }
    }

    private void ListenForClients()
    {
        var address = _networkOptions.Game.Ip;
        var port = _networkOptions.Game.Port;
        var backlog = _networkOptions.Backlog;

        if (!IPAddress.TryParse(address, out var addr))
        {
            _logger.LogError("Failed to parse IP: {address}", address);
            return;
        }

        var clientListenerEndPoint = new IPEndPoint(addr, port);
        _clientListener = new Socket(clientListenerEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _clientListener.Bind(clientListenerEndPoint);
        _clientListener.Listen(backlog);

        _logger.LogInformation("Listening for clients on {address}:{port}", address, port);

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
            try
            {
                var clientSocket = await _clientListener.AcceptAsync();
                clientSocket.NoDelay = true;

                var client = _networkService.CreateGameClient(clientSocket);

                _logger.LogDebug("Client connected {clientTag}", client.ClientTag);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Could not accept a client");
            }
        }
    }
}