using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Interfaces;

/// <summary>
/// The death/respawn foundation: a dead player character is brought back at its return point by
/// <c>TM_CS_RESURRECTION</c> (513).
/// </summary>
public interface IResurrectionService
{
    void Rebirth(GameClient client) { }
    void Resurrect(GameClient client, GameActionPackets.ResurrectionRequest request);
}
