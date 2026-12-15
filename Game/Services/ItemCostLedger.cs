using System;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// The bag side of a spell paid in items (<c>EF_ADD_STATE_BY_USING_ITEM</c>, 314): <c>StructSkill::Cast</c> refuses
/// <c>NOT_ENOUGH_ITEM</c> without <c>var(level)</c> units of item <c>var0</c> in the bag, <c>ProcSkill</c> erases them
/// when the spell fires (<c>StructSkill.cpp:1852-1867</c>, <c>3404-3420</c>). Worn items do not count.
/// </summary>
public interface IItemCostLedger
{
    Task<long> CountAsync(string characterName, int itemCode);

    /// <summary>Erases <paramref name="count"/> units, stack by stack, with their 254/255; false when fewer were there.</summary>
    Task<bool> SpendAsync(GameClient client, int itemCode, long count);
}

public sealed class ItemCostLedger : IItemCostLedger
{
    private readonly ILogger _logger = Log.ForContext<ItemCostLedger>();
    private readonly ICharacterService _characters;

    public ItemCostLedger(ICharacterService characters) => _characters = characters;

    public async Task<long> CountAsync(string characterName, int itemCode)
    {
        var items = await _characters.GetCarriedItemsAsync(characterName);
        long total = 0;
        foreach (var carried in items)
        {
            if (carried.ItemResourceId == itemCode && carried.WearInfo == ItemWearType.None) total += carried.Amount;
        }

        return total;
    }

    public async Task<bool> SpendAsync(GameClient client, int itemCode, long count)
    {
        try
        {
            var items = await _characters.GetCarriedItemsAsync(client.ConnectionInfo.CharacterName);
            foreach (var carried in items)
            {
                if (count <= 0) break;
                if (carried.ItemResourceId != itemCode || carried.WearInfo != ItemWearType.None) continue;
                var taken = Math.Min(count, carried.Amount);
                var remaining = await _characters.ConsumeItemAsync(client.ConnectionInfo.CharacterName,
                    (uint)carried.Id, taken);
                if (remaining is null) continue;
                count -= taken;
                client.Connection.Send(remaining == 0
                    ? GameCharacterPackets.BuildDestroyItem((uint)carried.Id)
                    : GameCharacterPackets.BuildUpdateItemCount((uint)carried.Id, remaining.Value));
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not spend the item cost of a spell for {clientTag}", client.ClientTag);
            return false;
        }

        return count <= 0;
    }
}
