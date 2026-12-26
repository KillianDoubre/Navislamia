using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Packets;
using Serilog;

namespace Navislamia.AuthServer.Net;

public sealed class PacketServer
{
    private static readonly int HeaderSize = Marshal.SizeOf<Header>();

    private readonly string _name;
    private readonly string _ip;
    private readonly int _port;
    private readonly bool _useCipher;
    private readonly string _cipherKey;
    private readonly Func<IPAddress?, IPacketSession> _sessions;
    private readonly ListenerRules _rules;
    private readonly ILogger _logger;

    private Socket? _listener;

    public PacketServer(string name, string ip, int port, bool useCipher, string cipherKey,
        Func<IPAddress?, IPacketSession> sessions, ILogger logger, ListenerRules? rules = null)
    {
        _name = name;
        _ip = ip;
        _port = port;
        _useCipher = useCipher;
        _cipherKey = cipherKey;
        _sessions = sessions;
        _rules = rules ?? new ListenerRules();
        _logger = logger;
    }

    /// <summary>The port really listened on, the system's choice when 0 was asked.</summary>
    public int Port => ((IPEndPoint)_listener!.LocalEndPoint!).Port;

    public void Start()
    {
        var endPoint = new IPEndPoint(IPAddress.Parse(_ip), _port);
        _listener = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _listener.Bind(endPoint);
        _listener.Listen(100);

        _logger.Information("{name} listening on {ip}:{port}", _name, _ip, _port);
        Task.Run(AcceptLoop);
    }

    /// <summary>
    /// Accepts for the life of the server. A peer gone before it was accepted, or too many sockets open, fails one accept: it
    /// used to end this loop for good, and nobody could log in again.
    /// </summary>
    private async Task AcceptLoop()
    {
        while (true)
        {
            Socket? socket = null;
            try
            {
                socket = await _listener!.AcceptAsync();
                socket.NoDelay = true;
                WireConnection(socket);
            }
            catch (ObjectDisposedException) when (socket is null)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "{name}: could not accept a connection", _name);
                socket?.Dispose();
                // Out of sockets, the next accept fails at once too.
                if (socket is null) await Task.Delay(100);
            }
        }
    }

    /// <remarks>
    /// The receive callback only frames packets and queues them; a per-connection loop dispatches them in
    /// arrival order. Dispatch used to run inside the callback as <c>dispatch(packet).GetAwaiter()
    /// .GetResult()</c>, so every account lookup blocked an I/O completion thread for the length of a
    /// database round trip. The queue keeps what that gave for free: one connection's requests are answered
    /// one at a time, in order, which the login sequence depends on.
    /// </remarks>
    private void WireConnection(Socket socket)
    {
        Connection connection = _useCipher
            ? new CipherConnection(socket, _cipherKey)
            : new Connection(socket);
        var address = connection.RemoteAddress;
        if (address is null || _rules.Accepts?.Invoke(address) == false)
        {
            _logger.Warning("{name}: {address} is not allowed on this port", _name, address);
            socket.Dispose();
            return;
        }

        var ticket = _rules.Guard?.Enter(address, () =>
        {
            _logger.Debug("{name}: {address} did not log in in time", _name, address);
            connection.Disconnect();
        });
        if (_rules.Guard is not null && ticket is null)
        {
            _logger.Warning("{name}: too many connections of {address} have not logged in, another is refused", _name, address);
            socket.Dispose();
            return;
        }

        _logger.Debug("{name}: client connected", _name);
        var session = _sessions(address);
        if (session is IPushSession pushing) pushing.Push = connection.Send;
        var budget = new FrameBudget(_rules.FramesPerSecond);
        var inbox = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        connection.OnDataSent = _ => { };
        connection.OnDisconnected = () =>
        {
            inbox.Writer.TryComplete();
            ticket?.Dispose();
            _logger.Debug("{name}: client disconnected", _name);
        };
        connection.OnDataReceived = bytesReceived => OnDataReceived(connection, inbox.Writer, budget, bytesReceived);
        connection.Start();

        _ = DispatchLoop(connection, session, ticket, inbox.Reader);
    }

    private void OnDataReceived(Connection connection, ChannelWriter<byte[]> inbox, FrameBudget budget, int bytesReceived)
    {
        var remaining = bytesReceived;

        while (remaining >= HeaderSize)
        {
            var header = new Header(connection.Peek(HeaderSize));

            // A length shorter than the header would never advance this loop.
            if (header.Length < HeaderSize)
            {
                _logger.Warning("{name}: invalid frame length {length}; disconnecting", _name, header.Length);
                connection.Disconnect();
                return;
            }

            if (header.Length > remaining)
            {
                return;
            }

            if (!budget.TryTake())
            {
                _logger.Warning("{name}: {address} sends too many frames; disconnecting", _name, connection.RemoteIp);
                connection.Disconnect();
                return;
            }

            var packet = connection.Read((int)header.Length);
            remaining -= packet.Length;
            if (!inbox.TryWrite(packet)) CryptographicOperations.ZeroMemory(packet);
        }
    }

    private async Task DispatchLoop(Connection connection, IPacketSession session, IDisposable? ticket, ChannelReader<byte[]> inbox)
    {
        await foreach (var packet in inbox.ReadAllAsync())
        {
            try
            {
                var response = await session.DispatchAsync(packet);
                if (session.LoggedIn) ticket?.Dispose();
                if (response is not null)
                {
                    connection.Send(response);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "{name}: error handling packet ID {id}", _name,
                    BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4, 2)));
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
        }
    }
}
