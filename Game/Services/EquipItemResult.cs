using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

public enum EquipItemOutcome
{
    Success,
    NotFound,
    AlreadyWorn
}

public readonly record struct EquipItemResult(
    EquipItemOutcome Outcome,
    CharacterEntity Character,
    ItemEntity Equipped,
    ItemEntity Displaced)
{
    /// <summary>Everything the item took off, <see cref="Displaced"/> included.</summary>
    public IReadOnlyList<ItemEntity> TakenOff { get; init; } =
        Displaced is null ? System.Array.Empty<ItemEntity>() : new[] { Displaced };
}
