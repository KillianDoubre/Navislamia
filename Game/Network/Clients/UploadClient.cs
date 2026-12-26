using System;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Upload;

namespace Navislamia.Game.Network.Clients;

/// <summary>The line to the upload server, which receives the icons and banners of the guilds.</summary>
public sealed class UploadClient(NetworkService network, TimeSpan? initialReconnectDelay = null, TimeSpan? maxReconnectDelay = null)
    : ServerLine(network, ClientType.Upload, network.NetworkOptions.Upload.Ip, network.NetworkOptions.Upload.Port,
        initialReconnectDelay, maxReconnectDelay)
{
    /// <summary>Sends <c>TS_SU_LOGIN</c> using the configured server name.</summary>
    public override void SendServerLogin() =>
        SendMessage(new Packet<TS_SU_LOGIN>((ushort)UploadPackets.TS_SU_LOGIN, new TS_SU_LOGIN(Network.ServerOptions.Name)));

    protected override void Receive(ushort id, byte[] frame)
    {
        switch (id)
        {
            case (ushort)UploadPackets.TM_US_UPLOAD:
                if (Ready && GuildUploadPackets.TryReadUpload(frame, out var upload)) _ = Network.GuildUploads.Received(upload);
                break;
            case (ushort)UploadPackets.TM_US_REQUEST_UPLOAD: break;
            case (ushort)UploadPackets.TS_US_LOGIN_RESULT: Execute(new Packet<TS_US_LOGIN_RESULT>(frame)); break;
            default: LogUnknown(id, frame); break;
        }
    }
}
