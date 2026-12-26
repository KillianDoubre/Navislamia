using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services.Stats;

public interface IItemStatCatalog
{
    IReadOnlyList<StatEffect> GetEffects(int itemResourceId);

    ItemType? GetWeaponType(int itemResourceId);

    /// <summary>The <c>AttackRange</c> a weapon gives: its <c>range</c> × 100; 0 when not a weapon or unknown.</summary>
    float GetAttackRange(int itemResourceId) => 0f;

    /// <summary><c>BOW_INTERVAL</c> (34): the share of the attack interval a bow or a crossbow rests after its shot.</summary>
    float GetBowInterval(int itemResourceId) => 0f;

    /// <summary><c>CLASS_SHIELD</c> (210): what <c>IsWearShield</c> asks of the shield slot.</summary>
    bool IsShield(int itemResourceId) => false;

    /// <summary>The belt slots an item opens: its <c>BELT_SLOT</c> options plus its first socket, 0 to 6.</summary>
    int GetBeltSlots(ItemEntity belt) => 0;

    /// <summary>The lak a worn item stores (<c>MAX_CHAOS</c>, a chaos necklace); 0 for any other item.</summary>
    int GetChaosCapacity(ItemEntity item) => 0;
}
