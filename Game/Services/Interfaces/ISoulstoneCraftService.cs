using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// The engine of <c>TM_CS_SOULSTONE_CRAFT</c> (260): the framing rule of the socle, plus what the frame
/// does.
/// </summary>
public interface ISoulstoneCraftService
{
    /// <summary>
    /// Reads a 260 frame out of <paramref name="packet"/>, judges it against the character's own items and
    /// the item resource table, then sockets the stones it names.
    /// </summary>
    Task HandleAsync(GameClient client, byte[] packet);

    /// <summary>Reads a 262 frame and repairs the stones it names, for lak.</summary>
    Task RepairAsync(GameClient client, byte[] packet) => Task.CompletedTask;
}
