using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Serilog;

namespace Navislamia.Game.Network.Clients;

/// <summary>
/// The line this server opens to another one, the AuthServer or its upload server: it logs in, and when the line falls it
/// comes back and logs in again until this server stops.
/// </summary>
public abstract class ServerLine : Client
{
    private static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = Log.ForContext<ServerLine>();
    protected readonly NetworkService Network;
    private readonly string _name;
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

    protected ServerLine(NetworkService network, ClientType type, string ip, int port, TimeSpan? initialReconnectDelay,
        TimeSpan? maxReconnectDelay) : base(network, type,
        type == ClientType.Auth ? new AuthActions(network) : new UploadActions(network))
    {
        Network = network;
        _name = type.ToString();
        _ip = ip;
        _port = port;
        _initialReconnectDelay = initialReconnectDelay ?? DefaultInitialDelay;
        _maxReconnectDelay = maxReconnectDelay ?? DefaultMaxDelay;
        CreateClientConnection(_ip, _port);
    }

    private void CreateClientConnection(string ip, int port)
    {
        if (!IPAddress.TryParse(ip, out var ipParsed))
        {
            _logger.Error("Failed to parse ip {ip} of the {server} server", ip, _name);
            return;
        }

        var endPoint = new IPEndPoint(ipParsed, port);
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect(endPoint.Address, endPoint.Port);

        AttachConnection(socket);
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

    /// <summary>Introduces this server to the other one.</summary>
    public abstract void SendServerLogin();

    /// <summary>One whole frame of the other server.</summary>
    protected abstract void Receive(ushort id, byte[] frame);

    protected virtual void OnLineLost() { }

    protected override void OnServiceDisconnected()
    {
        Ready = false;
        OnLineLost();
        if (IsDisposed || _shutdown.IsCancellationRequested)
        {
            return;
        }

        _logger.Warning("Disconnected from {server} server {ip}:{port}; scheduling reconnect", _name, _ip, _port);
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
            _logger.Error("Cannot reconnect to {server} server: invalid ip {ip}", _name, _ip);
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
                    SendServerLogin();
                    Volatile.Write(ref _reconnecting, 0);
                    // Closed as soon as opened: its end found this loop still running and started no other.
                    if (!Connection.Connected)
                    {
                        StartReconnectLoop();
                        return;
                    }

                    _logger.Information("Reconnected to {server} server {ip}:{port} and re-sent server login", _name, _ip, _port);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    socket?.Dispose();
                    return;
                }
                catch (Exception ex)
                {
                    // Whatever it was, the line is tried again: a server that stopped trying would refuse every login in silence.
                    socket?.Dispose();
                    _logger.Debug("{server} server {ip}:{port} reconnect attempt failed ({message}); retrying in {delayMs} ms",
                        _name, _ip, _port, ex.Message, (int)delay.TotalMilliseconds);
                    delay = TimeSpan.FromMilliseconds(Math.Min(_maxReconnectDelay.TotalMilliseconds,
                        Math.Max(1, delay.TotalMilliseconds * 2)));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Clean shutdown.
        }
    }

    public override void SendMessage(IPacket msg)
    {
        var connection = Connection;
        if (connection is null || !connection.Connected)
        {
            _logger.Warning("Dropping {name} ({id}) because the {server} server connection is not established",
                msg.StructName, msg.Id, _name);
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
            // A length shorter than its own header would read nothing and turn here for ever.
            if (header.Checksum != header.CalculateChecksum() || header.Length < Marshal.SizeOf<Header>())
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

            Receive(header.ID, msgBuffer);
        }
    }

    protected void LogUnknown(ushort id, byte[] frame) =>
        _logger.Debug("Undefined packet ID: {id} Length: {length}) received from {clientTag}", id, frame.Length, ClientTag);

    protected void Execute(IPacket msg)
    {
        _logger.Debug("{name}({id}) Length: {length} received from {clientTag}", msg.StructName, msg.Id, msg.Length, ClientTag);
        Actions.Execute(this, msg);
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
