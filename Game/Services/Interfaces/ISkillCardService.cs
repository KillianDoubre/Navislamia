using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Interfaces;

public interface ISkillCardService
{
    /// <summary>
    /// Handles one <c>TM_CS_BIND_SKILLCARD</c> (284): refuses through <c>TS_SC_RESULT</c> when the card
    /// cannot be bound, and reports the bind with the <c>TM_SC_SKILLCARD_INFO</c> (286) echo naming the
    /// character when it can.
    /// </summary>
    Task BindAsync(GameClient client, GameActionPackets.BindSkillCardRequest request);

    /// <summary>
    /// Handles one <c>TM_CS_UNBIND_SKILLCARD</c> (285): refuses through <c>TS_SC_RESULT</c> when the
    /// card cannot be unbound, and reports the cleared bind with the <c>TM_SC_SKILLCARD_INFO</c> (286)
    /// echo when it can. Nothing else is sent on success: the reference has no success result.
    /// </summary>
    Task UnbindAsync(GameClient client, GameActionPackets.UnbindSkillCardRequest request);

    /// <summary>
    /// Emits <c>TM_SC_SKILLCARD_INFO</c> (286) at login for every skill card already bound to the character
    /// so the client shows it as equipped and sends 285 (unbind) instead of 284 (bind).
    /// </summary>
    void SendBoundSkillCards(GameClient client, uint characterHandle, IEnumerable<ItemEntity> items) { }
}
