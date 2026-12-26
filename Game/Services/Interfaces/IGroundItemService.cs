using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

public interface IGroundItemService
{
    void RemoveDungeonItems(byte layer, int cellX, int cellY) { }
    void Sync(GameClient client);
    void LeaveWorld(GameClient client);

    /// <summary>
    /// The drops of a killed monster, on the ground where it fell. <paramref name="monsterInstanceId"/> is
    /// the corpse the loot is announced from: each recipient sees <c>TM_SC_ITEM_DROP_INFO</c> (282) before
    /// the object's <c>ENTER</c>. <paramref name="lootFactor"/> is the level-gap malus on every chance
    /// (<see cref="Navislamia.Game.Services.MonsterRewardRules.LootFactor"/>).
    /// </summary>
    void DropForMonster(GameClient killer, int monsterId, float x, float y, float z,
        long monsterInstanceId = 0, double lootFactor = 1);
    void DropGoldForMonster(GameClient killer, long amount, float x, float y, float z, long monsterInstanceId = 0);

    /// <summary>
    /// The loot of a kill with its whole <c>pick_up_order</c> (<c>StructMonster::onDead</c>): <paramref name="killer"/>
    /// is the first contributing group's representative, <paramref name="following"/> the next two, and
    /// <paramref name="unclaimed"/> a raid boss's loot, whose order the official leaves empty.
    /// </summary>
    /// <param name="itemChance">The killer's <c>fItemChance</c> (luck / 5, the Grace's +50…): <c>checkDrop</c> multiplies every
    /// slot's chance by <c>1 + itemChance × 0.01</c> (<c>StructMonster.cpp:1794</c>, <c>:1820</c>).</param>
    /// <param name="cardChance">What the killer's states add to the factor on creature cards (0.1 for +10 %).</param>
    void DropForMonster(GameClient killer, int monsterId, float x, float y, float z, long monsterInstanceId,
        double lootFactor, System.Collections.Generic.IReadOnlyList<GameClient> following, bool unclaimed,
        double itemChance = 0, double cardChance = 0) =>
        DropForMonster(killer, monsterId, x, y, z, monsterInstanceId, lootFactor);

    /// <summary>The gold pile of a kill, with the same order as its loot.</summary>
    void DropGoldForMonster(GameClient killer, long amount, float x, float y, float z, long monsterInstanceId,
        System.Collections.Generic.IReadOnlyList<GameClient> following, bool unclaimed) =>
        DropGoldForMonster(killer, amount, x, y, z, monsterInstanceId);
    /// <summary>
    /// An item a quest's drop group gave for a kill of <paramref name="owner"/>. It carries the order of the owner's group
    /// like any loot, and only a player whose quests ask for it takes it (<see cref="GroundItem.QuestItem"/>).
    /// </summary>
    void DropQuestItem(GameClient owner, int itemId, float x, float y, float z);

    /// <summary>
    /// <c>TM_CS_DROP_ITEM</c> (203): drops <paramref name="count"/> units of an inventory item on the
    /// ground at the character's own position. Answers with <c>TM_SC_DROP_RESULT</c> (205) alone on a
    /// refusal, and with the ground spawn then the inventory erase before the result on a success.
    /// </summary>
    Task DropFromInventoryAsync(GameClient client, uint itemHandle, int count);

    Task TakeAsync(GameClient client, uint itemHandle);

    /// <summary>
    /// <c>TM_CS_TAKE_ITEM</c> with its <c>taker_handle</c>: the master's collecting pet takes the item when it is
    /// named (official <c>onTakeItem</c>), the player otherwise.
    /// </summary>
    Task TakeAsync(GameClient client, uint takerHandle, uint itemHandle) => TakeAsync(client, itemHandle);

    /// <summary>
    /// The nearest ground item <paramref name="owner"/> may take, on its layer, within
    /// <paramref name="range"/> of (<paramref name="x"/>, <paramref name="y"/>) and not already being taken —
    /// what a pet goes for. False when there is none.
    /// </summary>
    bool TryFindNearest(GameClient owner, float x, float y, byte layer, float range, out GroundItemSpot spot);

    /// <summary>
    /// A pet takes a ground item for its master: the manual pickup, with the pet as the actor
    /// <c>TS_SC_TAKE_ITEM_RESULT</c> animates and no <c>TS_SC_RESULT</c>, since no <c>TM_CS_TAKE_ITEM</c> was
    /// sent. False when the item is gone, not the master's, or could not be added.
    /// </summary>
    Task<bool> TakeForPetAsync(GameClient owner, uint itemHandle, uint petHandle);
}

/// <summary>Where a ground item lies, as a pet needs it to walk there.</summary>
public readonly record struct GroundItemSpot(uint Handle, float X, float Y);
