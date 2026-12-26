using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>
/// The balances of a character once a payment is made. The purse of a character in the world is its session's: the row
/// takes them whole, in the same save as the items, so a server that stops leaves both or neither.
/// </summary>
public readonly record struct Purse(long Gold, int? HuntaholicPoint = null, decimal? ImmoralPoint = null);

/// <summary><paramref name="Count"/> units of an item to give, with its sockets when they say something.</summary>
public readonly record struct ItemGrant(int Code, long Count, long[] Sockets = null);

/// <summary>What <see cref="ICharacterService.DealAsync"/> takes, gives and pays, in one save.</summary>
public sealed record ItemDeal
{
    /// <summary>The item to take units from, 0 for none.</summary>
    public uint TakenHandle { get; init; }

    /// <summary>
    /// The units to take, judged on the item as it is held under the database gate: another request may have worn it, lent
    /// it or sold part of the pile since. Zero refuses the whole deal.
    /// </summary>
    public Func<ItemEntity, long> TakenCount { get; init; }

    public IReadOnlyList<ItemGrant> Given { get; init; } = Array.Empty<ItemGrant>();

    /// <summary>The balances to write, read when they are; null when no money moves.</summary>
    public Func<Purse> Purse { get; init; }
}

/// <summary>
/// A deal done: what was taken, and the rows that hold what was given (the pile of the bag when one took it).
/// </summary>
public sealed record ItemDealResult(bool Done, ItemRemoval Taken, IReadOnlyList<ItemEntity> Given)
{
    public static readonly ItemDealResult Refused = new(false, default, Array.Empty<ItemEntity>());
}
