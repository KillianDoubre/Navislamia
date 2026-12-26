using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.Services.Pets;

/// <summary>
/// The pet's pickup filter, the value of <c>TM_CS_SET_PET_FILTER</c> (355): which ground items the pet collects, by
/// the item's <c>type</c> column (<see cref="ItemBaseType"/>). Ported bit for bit from the 7.3 client's own gather
/// (<c>SFrame.exe</c> @<c>0x473ea3</c>, the <c>GetItemObjects_For_PetAutoGather</c> that <c>SGameLocalPet</c> calls
/// with the filter, @<c>0x6cd89e</c>), whose window labels are the client's strings "Pickup Filter — All, Consumable,
/// Soulstone, Cube, Card, Gear, Etc". No official server reads 355: the client filters its own pet. This server also
/// gathers for the pet, so it follows the same rule.
/// </summary>
public static class PetPickupFilter
{
    public const uint Consumable = 0x01;
    public const uint Soulstone = 0x02;
    public const uint Cube = 0x04;
    public const uint Card = 0x08;
    public const uint Gear = 0x10;
    public const uint Etc = 0x20;

    /// <summary>"All": compared for equality (<c>cmp $0x3f</c>), not as a mask; only it lets a charm through.</summary>
    public const uint All = 0x3f;

    /// <summary>
    /// Server default: <see cref="All"/> (<c>0x3f</c>). The 7.3 client (<c>SFrame.exe</c>) defaults its local
    /// <c>PET_PICKUP_FILTER</c> to <c>0x1f</c> (excluding <see cref="Etc"/>) at <c>0x65048e</c>, and its
    /// <c>TM_CS_SET_PET_FILTER</c> (355) serializer at <c>0x48e200</c> has no callers, so the client never
    /// reports option changes to the server. Defaulting to <see cref="All"/> ensures server-side auto-gather
    /// collects every drop (including <see cref="Etc"/> crafting/soul items) while still honoring explicit 355 frames.
    /// </summary>
    public const uint Default = All;

    /// <summary>
    /// Whether the pet collects an item of <paramref name="type"/> under <paramref name="filter"/>. A reusable item
    /// (<see cref="ItemBaseType.Use"/>, the cages among them) is always collected. <c>null</c> is an item with no
    /// client record — gold, code 0 — whose category the client reads from a fallback record that nothing
    /// establishes: it is collected.
    /// </summary>
    public static bool Collects(uint filter, ItemBaseType? type)
    {
        if (type is not { } kind || filter == All || kind == ItemBaseType.Use)
        {
            return true;
        }

        var bit = kind switch
        {
            ItemBaseType.Supply => Consumable,
            ItemBaseType.Soulstone => Soulstone,
            ItemBaseType.Cube => Cube,
            ItemBaseType.Card => Card,
            ItemBaseType.Armor => Gear,
            ItemBaseType.Etc => Etc,
            _ => 0u
        };
        return (filter & bit) != 0;
    }
}
