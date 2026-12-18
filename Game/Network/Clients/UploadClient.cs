using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Navislamia.Game.Network.Packets.Upload;
using Serilog;

namespace Navislamia.Game.Network.Clients;

public class UploadClient : Client
{
    private static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = Log.ForContext<UploadClient>();
    private readonly NetworkService _network;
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

    public UploadClient(NetworkService networkService, TimeSpan? initialReconnectDelay = null,
        TimeSpan? maxReconnectDelay = null) : base(networkService, ClientType.Upload)
    {
        _network = networkService;
        _ip = networkService.NetworkOptions.Upload.Ip;
        _port = networkService.NetworkOptions.Upload.Port;
        _initialReconnectDelay = initialReconnectDelay ?? DefaultInitialDelay;
        _maxReconnectDelay = maxReconnectDelay ?? DefaultMaxDelay;
        CreateClientConnection(_ip, _port);
    }

    private void CreateClientConnection(string ip, int port)
    {
        if (!IPAddress.TryParse(ip, out var ipParsed))
        {
            _logger.Error("Failed to parse ip {ip} for Upload", ip);
            return;
        }

        var uploadEndpoint = new IPEndPoint(ipParsed, port);
        var uploadSock = new Socket(uploadEndpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        uploadSock.Connect(uploadEndpoint.Address, uploadEndpoint.Port);

        AttachConnection(uploadSock);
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

    /// <summary>Sends <c>TS_SU_LOGIN</c> using the configured server name.</summary>
    public void SendServerLogin()
    {
        var msg = new Packet<TS_SU_LOGIN>((ushort)UploadPackets.TS_SU_LOGIN,
            new TS_SU_LOGIN(_network.ServerOptions.Name));
        SendMessage(msg);
    }

    protected override void OnServiceDisconnected()
    {
        Ready = false;
        if (IsDisposed || _shutdown.IsCancellationRequested)
        {
            return;
        }

        _logger.Warning("Disconnected from Upload server {ip}:{port}; scheduling reconnect", _ip, _port);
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
            _logger.Error("Cannot reconnect to Upload server: invalid ip {ip}", _ip);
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
                    _logger.Information("Reconnected to Upload server {ip}:{port} and re-sent server login", _ip, _port);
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
                    _logger.Debug("Upload server {ip}:{port} reconnect attempt failed ({message}); retrying in {delayMs} ms",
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
            _logger.Warning("Dropping {name} ({id}) because Upload server connection is not established",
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

            if (header.ID == (ushort)UploadPackets.TM_US_UPLOAD)
            {
                if (Ready && GuildUploadPackets.TryReadUpload(msgBuffer, out var upload) && _network.GuildService is { } guilds)
                    _ = guilds.CompleteUploadAsync(upload);
                continue;
            }
            if (header.ID == (ushort)UploadPackets.TM_US_REQUEST_UPLOAD) continue;

            // Check for packets that haven't been defined yet (development)
            if (!Enum.IsDefined(typeof(UploadPackets), header.ID))
            {
                _logger.Debug("Undefined packet ID: {id} Length: {length}) received from {clientTag}", header.ID,
                    header.Length, ClientTag);
                continue;
            }

            IPacket msg = header.ID switch
            {
                (ushort)UploadPackets.TS_US_LOGIN_RESULT => new Packet<TS_US_LOGIN_RESULT>(msgBuffer),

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
