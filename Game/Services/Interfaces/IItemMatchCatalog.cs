using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services;

/// <summary>
/// The four item-resource columns the crafting conditions compare, for every item resource. Loading the
/// whole table once is what NGemity does with its item templates (<c>ObjectMgr.cpp:1108-1146</c>), and the
/// conditions are read per material on the resolution path, so the lookup has to be in memory.
/// </summary>
public interface IItemMatchCatalog
{
    /// <summary>
    /// The template columns of an item resource. Returns <c>false</c> when the resource is unknown to the
    /// catalog: the caller must then refuse the frame rather than judge conditions on a zeroed row.
    /// </summary>
    bool TryGetFields(long resourceId, out ItemMatchFields fields);

    /// <summary>
    /// Resolves the canonical skill card item resource id for <paramref name="skillId"/> (<c>ItemGroup.Skillcard</c>,
    /// lowest item code when pre-enhanced or event duplicates exist).
    /// </summary>
    bool TryGetSkillCardForSkill(int skillId, out int itemResourceId)
    {
        itemResourceId = 0;
        return false;
    }

    /// <summary>
    /// The ethereal maximum of a creature card at an enhancement (<c>CreatureEnhance.card_durability</c>): unlike any other
    /// item it does not come from the resource. 0 for a card never enhanced.
    /// </summary>
    int CardDurability(int enhance) => 0;
}
