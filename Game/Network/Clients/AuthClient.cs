using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Serilog;

namespace Navislamia.Game.Network.Clients;

public class AuthClient : Client
{
    private static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = Log.ForContext<AuthClient>();
    private readonly NetworkService _networkService;
    private readonly string _ip;
    private readonly int _port;
    private readonly TimeSpan _initialReconnectDelay;
    private readonly TimeSpan _maxReconnectDelay;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _ready;
    private int _reconnecting;

    public bool Ready
    {
        get => Volatile.Read(ref _ready);
        set => Volatile.Write(ref _ready, value);
    }

    public AuthClient(NetworkService networkService, TimeSpan? initialReconnectDelay = null,
        TimeSpan? maxReconnectDelay = null) : base(networkService, ClientType.Auth)
    {
        _networkService = networkService;
        _ip = networkService.NetworkOptions.Auth.Ip;
        _port = networkService.NetworkOptions.Auth.Port;
        _initialReconnectDelay = initialReconnectDelay ?? DefaultInitialDelay;
        _maxReconnectDelay = maxReconnectDelay ?? DefaultMaxDelay;
        CreateClientConnection(_ip, _port);
    }

    private void CreateClientConnection(string ip, int port)
    {
        if (!IPAddress.TryParse(ip, out var ipParsed))
        {
            _logger.Error("Failed to parse ip {ip} for auth", ip);
            return;
        }

        var authEndPoint = new IPEndPoint(ipParsed, port);
        var authSock = new Socket(authEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        authSock.Connect(authEndPoint.Address, authEndPoint.Port);

        AttachConnection(authSock);
    }

    private void AttachConnection(Socket socket)
    {
        var previous = Connection;
        if (previous is not null)
        {
            previous.OnDisconnected = null;
            previous.OnDataReceived = null;
            previous.OnDataSent = null;
            previous.Disconnect();
        }

        var next = new Connection(socket)
        {
            OnDataSent = OnDataSent,
            OnDataReceived = OnDataReceived,
            OnDisconnected = OnDisconnect
        };
        Connection = next;
        next.Start();
    }

    /// <summary>Sends <c>TS_GA_LOGIN</c> using the configured server and game network options.</summary>
    public void SendServerLogin()
    {
        var server = _networkService.ServerOptions;
        var game = _networkService.NetworkOptions.Game;
        var msg = new Packet<TS_GA_LOGIN>((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(server.Index, server.Name, server.ScreenshotUrl, (byte)server.IsAdultServer, game.Ip, game.Port));
        SendMessage(msg);
    }

    protected override void OnServiceDisconnected()
    {
        Ready = false;
        _networkService.SecurityNoService?.OnAuthDisconnected();
        if (IsDisposed || _shutdown.IsCancellationRequested)
        {
            return;
        }

        _logger.Warning("Disconnected from Auth server {ip}:{port}; scheduling reconnect", _ip, _port);
        StartReconnectLoop();
    }

    private void StartReconnectLoop()
    {
        if (Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(ReconnectLoopAsync);
    }

    private async Task ReconnectLoopAsync()
    {
        if (!IPAddress.TryParse(_ip, out var ipParsed))
        {
            _logger.Error("Cannot reconnect to Auth server: invalid ip {ip}", _ip);
            Volatile.Write(ref _reconnecting, 0);
            return;
        }

        var delay = _initialReconnectDelay;
        var token = _shutdown.Token;

        try
        {
            while (!token.IsCancellationRequested && !IsDisposed)
            {
                await Task.Delay(delay, token);

                Socket socket = null;
                try
                {
                    var endPoint = new IPEndPoint(ipParsed, _port);
                    socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(endPoint, token);

                    if (token.IsCancellationRequested || IsDisposed)
                    {
                        socket.Dispose();
                        return;
                    }

                    AttachConnection(socket);
                    Volatile.Write(ref _reconnecting, 0);
                    SendServerLogin();
                    _logger.Information("Reconnected to Auth server {ip}:{port} and re-sent server login", _ip, _port);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    socket?.Dispose();
                    return;
                }
                catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                {
                    socket?.Dispose();
                    _logger.Debug("Auth server {ip}:{port} reconnect attempt failed ({message}); retrying in {delayMs} ms",
                        _ip, _port, ex.Message, (int)delay.TotalMilliseconds);
                    delay = TimeSpan.FromMilliseconds(Math.Min(_maxReconnectDelay.TotalMilliseconds,
                        Math.Max(1, delay.TotalMilliseconds * 2)));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Clean shutdown.
        }
        finally
        {
            Volatile.Write(ref _reconnecting, 0);
        }
    }

    public override void SendMessage(IPacket msg)
    {
        var connection = Connection;
        if (connection is null || !connection.Connected)
        {
            _logger.Warning("Dropping {name} ({id}) because Auth server connection is not established",
                msg.StructName, msg.Id);
            return;
        }

        _logger.Debug("{name} ({id}) Length: {length} sent to {clientTag}", msg.StructName, msg.Id, msg.Length, ClientTag);
        connection.Send(msg.Data);
    }

    public override void OnDataReceived(int bytesReceived)
    {
        var connection = Connection;
        if (connection is null)
        {
            return;
        }

        var remainingData = bytesReceived;

        while (remainingData >= Marshal.SizeOf<Header>())
        {
            var header = new Header(connection.Peek(Marshal.SizeOf<Header>()));
            var isValidMsg = header.Checksum == header.CalculateChecksum();

            if (!isValidMsg)
            {
                connection.Disconnect();
                throw new Exception($"Invalid Message received from {ClientTag} !!!");
            }

            // A frame split across two TCP reads waits for its tail: reading it now would hand a truncated
            // packet to its handler and lose the rest of the stream's framing.
            if (header.Length > remainingData)
            {
                return;
            }

            var msgBuffer = connection.Read((int)header.Length);

            remainingData -= msgBuffer.Length;

            if (header.ID == AuthSecurityPackets.ReplyId)
            {
                if (AuthSecurityPackets.TryReadReply(msgBuffer, out var account, out var mode, out var success))
                    _ = _networkService.SecurityNoService?.CompleteAsync(account, mode, success);
                continue;
            }

            // Check for packets that haven't been defined yet (development)
            if (!Enum.IsDefined(typeof(AuthPackets), header.ID))
            {
                _logger.Debug("Undefined packet ID: {id} Length: {length}) received from {clientTag}", header.ID,
                    header.Length, ClientTag);
                continue;
            }

            IPacket msg = header.ID switch
            {
                (ushort)AuthPackets.TS_AG_LOGIN_RESULT => new Packet<TS_AG_LOGIN_RESULT>(msgBuffer),
                (ushort)AuthPackets.TS_AG_CLIENT_LOGIN => new Packet<TS_AG_CLIENT_LOGIN>(msgBuffer),
                // (ushort)AuthPackets.TM_AG_KICK_CLIENT => new Packet<TM_AG_KICK_CLIENT>(msgBuffer),

                _ => throw new Exception("Unknown Packet Type")
            };

            _logger.Debug("{name}({id}) Length: {length} received from {clientTag}", msg.StructName, msg.Id,
                msg.Length, ClientTag);

            Actions.Execute(this, msg);
        }
    }

    public override void Dispose()
    {
        Ready = false;
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        var conn = Connection;
        if (conn is not null) conn.OnDisconnected = null;
        base.Dispose();
        _shutdown.Dispose();
    }
}
