using System.Collections.Generic;

namespace Navislamia.Game.Services;

/// <summary>
/// The two game rules <c>TM_CS_SOULSTONE_CRAFT</c> (260) applies, kept out of the handler so they can be
/// judged on their own: what a socketing costs and how many identical stones an item accepts.
///
/// Both are the official <c>onSoulStoneCraft</c>'s.
/// </summary>
public static class SoulstoneCraftRules
{
    /// <summary>
    /// Gold divisor applied to the price of every provided stone, one integer division per slot
    /// (NGemity <c>WorldSession.cpp:1553</c> <c>nCraftCost += price / 10</c>).
    /// </summary>
    public const int PriceDivisor = 10;

    /// <summary>An item with three chassis or more takes two stones of the same effect.</summary>
    public const int ManySocketsDuplicationLimit = 2;

    public const int DefaultDuplicationLimit = 1;

    /// <summary>How many stones of the same profile an item with <paramref name="socketCount"/> chassis accepts.</summary>
    public static int DuplicationLimit(int socketCount)
    {
        return socketCount >= 3 ? ManySocketsDuplicationLimit : DefaultDuplicationLimit;
    }

    /// <summary>
    /// The gold a request costs: every provided stone's price divided by ten, the division done per stone
    /// as the reference accumulates it, then added up.
    /// </summary>
    public static long CraftCost(IReadOnlyList<int> prices)
    {
        var cost = 0L;
        if (prices is null)
        {
            return cost;
        }

        foreach (var price in prices)
        {
            cost += price / PriceDivisor;
        }

        return cost;
    }

    /// <summary>
    /// Whether the stones of one request, put in one after the other, keep to the limit: each is compared with the chassis as
    /// the stones before it left them, so a request cannot fill four chassis with what four requests could not.
    /// </summary>
    public static bool RespectsDuplicationLimit(IReadOnlyList<(int Slot, SoulstoneProfile Profile)> stones,
        IReadOnlyList<(int Slot, SoulstoneProfile Profile)> socketed, int socketCount)
    {
        var chassis = new List<(int Slot, SoulstoneProfile Profile)>(socketed);
        foreach (var stone in stones)
        {
            if (CountIdenticalSockets(stone.Profile, chassis, stone.Slot) >= DuplicationLimit(socketCount))
            {
                return false;
            }

            chassis.RemoveAll(entry => entry.Slot == stone.Slot);
            chassis.Add(stone);
        }

        return true;
    }

    /// <summary>
    /// How many chassis other than <paramref name="slot"/> already hold a stone of the same profile.
    /// The stone being socketed never counts against itself (<c>k != i</c>, <c>WorldSession.cpp:1535</c>),
    /// and a chassis the catalog does not know is left out of the count rather than compared.
    /// </summary>
    public static int CountIdenticalSockets(in SoulstoneProfile stone,
        IReadOnlyList<(int Slot, SoulstoneProfile Profile)> socketed, int slot)
    {
        var identical = 0;
        if (socketed is null)
        {
            return identical;
        }

        foreach (var entry in socketed)
        {
            if (entry.Slot != slot && entry.Profile == stone)
            {
                identical++;
            }
        }

        return identical;
    }
}
