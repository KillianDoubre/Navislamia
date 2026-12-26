using System;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Clients;

/// <summary>The line to the AuthServer.</summary>
public sealed class AuthClient(NetworkService network, TimeSpan? initialReconnectDelay = null, TimeSpan? maxReconnectDelay = null)
    : ServerLine(network, ClientType.Auth, network.NetworkOptions.Auth.Ip, network.NetworkOptions.Auth.Port,
        initialReconnectDelay, maxReconnectDelay)
{
    /// <summary>Sends <c>TS_GA_LOGIN</c> using the configured server and game network options.</summary>
    public override void SendServerLogin()
    {
        var server = Network.ServerOptions;
        var game = Network.NetworkOptions.Game;
        SendMessage(new Packet<TS_GA_LOGIN>((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(server.Index, server.Name, server.ScreenshotUrl, (byte)server.IsAdultServer, game.Ip, game.Port)));
    }

    protected override void OnLineLost() => Network.SecurityNoService.OnAuthDisconnected();

    protected override void Receive(ushort id, byte[] frame)
    {
        switch (id)
        {
            case AuthSecurityPackets.ReplyId:
                if (AuthSecurityPackets.TryReadReply(frame, out var account, out var mode, out var success))
                    _ = Network.SecurityNoService.CompleteAsync(account, mode, success);
                break;
            case (ushort)AuthPackets.TS_AG_LOGIN_RESULT: Execute(new Packet<TS_AG_LOGIN_RESULT>(frame)); break;
            case (ushort)AuthPackets.TS_AG_CLIENT_LOGIN: Execute(new Packet<TS_AG_CLIENT_LOGIN>(frame)); break;
            case (ushort)AuthPackets.TM_AG_KICK_CLIENT: Execute(new Packet<TS_AG_KICK_CLIENT>(frame)); break;
            default: LogUnknown(id, frame); break;
        }
    }
}
