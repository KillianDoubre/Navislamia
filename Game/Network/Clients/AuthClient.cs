using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Serilog;

namespace Navislamia.Game.Network.Clients;

public class AuthClient : Client
{
    private readonly ILogger _logger = Log.ForContext<AuthClient>();
    private readonly NetworkService _networkService;
    
    public bool Ready { get; set; }
    
    public AuthClient(NetworkService networkService) : base(networkService, ClientType.Auth)
    {
        _networkService = networkService;
        CreateClientConnection(networkService.NetworkOptions.Auth.Ip, networkService.NetworkOptions.Auth.Port);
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

        Connection = new Connection(authSock)
        {
            OnDataSent = OnDataSent,
            OnDataReceived = OnDataReceived,
            OnDisconnected = OnDisconnect
        };
        Connection.Start();
    }

    public override void SendMessage(IPacket msg)
    {
        _logger.Debug("{name} ({id}) Length: {length} sent to {clientTag}", msg.StructName, msg.Id, msg.Length, ClientTag);

        base.SendMessage(msg);
    }

    public override void OnDataReceived(int bytesReceived)
    {
        var remainingData = bytesReceived;

        while (remainingData >= Marshal.SizeOf<Header>())
        {
            var header = new Header(Connection.Peek(Marshal.SizeOf<Header>()));
            var isValidMsg = header.Checksum == header.CalculateChecksum();

            if (!isValidMsg)
            {
                Connection.Disconnect();
                throw new Exception($"Invalid Message received from {ClientTag} !!!");
            }

            // A frame split across two TCP reads waits for its tail: reading it now would hand a truncated
            // packet to its handler and lose the rest of the stream's framing.
            if (header.Length > remainingData)
            {
                return;
            }

            var msgBuffer = Connection.Read((int)header.Length);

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
}
