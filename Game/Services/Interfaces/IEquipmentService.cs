using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

public interface IEquipmentService
{
    Task UnequipAsync(GameClient client, GameActionPackets.PutoffItemRequest request);

    /// <summary>
    /// The server takes these pieces off, whatever a request would be refused for (dead, lak on the necklace, load): the
    /// item ran out or the character may no longer wear it. The client gets what a 201 would send, without a result.
    /// </summary>
    Task TakeOffAsync(GameClient client, IReadOnlyCollection<ItemWearType> slots) => Task.CompletedTask;

    /// <summary>After a change of job, race or skills: what the character may not wear any more goes back to the bag.</summary>
    Task TakeOffForbiddenAsync(GameClient client) => Task.CompletedTask;

    /// <summary>The look of the worn items (202), to the player and to those who see it.</summary>
    void PublishWear(GameClient client, CharacterEntity character) { }

    Task EquipAsync(GameClient client, GameActionPackets.PutonItemRequest request);

    /// <summary>
    /// <c>TM_CS_PUTON_ITEM_SET</c> (281): the 24 positional handles of one equipment set, already
    /// read from the frame. Zero entries are empty slots.
    /// </summary>
    Task EquipSetAsync(GameClient client, uint[] handles);

    /// <summary><c>TM_CS_SWAP_EQUIP</c> (223): the main and spare weapon sets change places.</summary>
    Task SwapAsync(GameClient client) => Task.CompletedTask;

    /// <summary>World entry (<c>DB_Login::readEquipItemList</c>): worn items that no longer qualify go back to the bag.</summary>
    Task RevalidateWornItemsAsync(Navislamia.Game.DataAccess.Entities.Telecaster.CharacterEntity character) =>
        Task.CompletedTask;

    /// <summary>
    /// The auction search's <c>is_equipable</c> filter (<c>SearchAndSendAuctionList</c>): an equipment the player
    /// could wear (levels, rank, class, race, job depth); anything that is not worn passes.
    /// </summary>
    bool CanWear(Navislamia.Game.Network.Clients.ConnectionInfo info, long itemResourceId) => true;

    /// <summary>
    /// <c>Puton(WEAR_RIDE_ITEM, pItem)</c> for a ride item used (<c>TOGGLE_STATE</c>): the item goes to slot 22, the
    /// one there back to the bag, with the 287s, the stats and the 202 a 200 would send but no result of its own.
    /// False when it cannot be worn.
    /// </summary>
    Task<bool> EquipRideItemAsync(GameClient client, uint itemHandle) => Task.FromResult(false);
}
