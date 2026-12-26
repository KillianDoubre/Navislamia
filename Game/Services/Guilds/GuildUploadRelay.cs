using System;
using System.Threading.Tasks;
using Navislamia.Game.Network.Packets.Upload;

namespace Navislamia.Game.Services.Guilds;

/// <summary>Attaches the existing authenticated upload connection without a guild/network dependency cycle.</summary>
public sealed class GuildUploadRelay
{
    public Func<bool> IsReady { get; set; } = () => false;
    public Action<byte[]> Send { get; set; }

    /// <summary>An image the upload server received.</summary>
    public Func<GuildUploadPackets.Upload, Task> Received { get; set; } = _ => Task.CompletedTask;
}
