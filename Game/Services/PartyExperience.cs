using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Services.Rates;

namespace Navislamia.Game.Services;

/// <summary>
/// How a group's experience and JP for a kill go to its members near the corpse
/// (<c>StructMonster.cpp</c>, <c>addEXP( pCorpse, nPartyID, exp, jp )</c>).
/// </summary>
/// <remarks>
/// A member alone near the corpse takes the whole amount, like a player without a party. From two on, the amount grows by
/// <c>2 % × n²</c>, then each takes the part its level is of the sum of the levels, less 10 % per ten levels it has under
/// the highest member beyond five. A party whose levels are too far apart loses a growing part of the amount, and all of
/// it from <c>online members + 40</c> levels on. Both amounts are rounded at random, so that small shares are not lost.
/// </remarks>
public sealed class PartyExperience
{
    /// <summary>The first level gap, beyond the number of online members, that lowers the amount.</summary>
    public const int PenaltyGap = 5;

    /// <summary>The level gap, beyond the number of online members, that leaves nothing.</summary>
    public const int ForbiddenGap = 40;

    private readonly long _exp;
    private readonly long _jp;
    private readonly IReadOnlyList<int> _levels;

    private PartyExperience(long exp, long jp, IReadOnlyList<int> levels)
    {
        _exp = exp;
        _jp = jp;
        _levels = levels;
    }

    /// <param name="levels">The levels of the members near the corpse.</param>
    /// <param name="onlineMembers">The party's members in game, the far ones included.</param>
    public static PartyExperience Of(long exp, long jp, IReadOnlyList<int> levels, int onlineMembers)
    {
        if (levels.Count < 2) return new PartyExperience(exp, jp, levels);

        var factor = GapFactor(levels.Max() - levels.Min(), levels.Count, onlineMembers);
        var bonus = 1 + levels.Count * levels.Count * 0.02;
        return new PartyExperience((long)(exp * factor * bonus), (long)(jp * factor * bonus), levels);
    }

    /// <summary>What the gap between the highest and the lowest member leaves of the amount.</summary>
    public static double GapFactor(int gap, int nearMembers, int onlineMembers)
    {
        if (gap < onlineMembers + PenaltyGap) return 1;
        if (gap >= onlineMembers + ForbiddenGap) return 0;
        return Math.Clamp(1 - Math.Pow(Math.Max(0, gap - nearMembers - PenaltyGap), 1.1) * 0.02, 0, 1);
    }

    /// <summary>The part of the member at <paramref name="index"/>: its level over the sum, less its own malus.</summary>
    public double Weight(int index)
    {
        if (_levels.Count < 2) return 1;

        var level = _levels[index];
        var steps = (_levels.Max() - level - PenaltyGap) / 10;
        return (double)level / Math.Max(1, _levels.Sum()) * Math.Clamp(1 - steps * 0.1, 0, 1);
    }

    /// <summary>
    /// What the member at <paramref name="index"/> receives for a monster of <paramref name="monsterLevel"/>. Experience
    /// never falls below one point times the server rate (<paramref name="floor"/>); JP can be nothing.
    /// </summary>
    public (long Exp, long Jp) For(int index, int monsterLevel, long floor, Random random)
    {
        var level = _levels[index];
        if (_levels.Count < 2)
        {
            return (MonsterRewardRules.PlayerExperience(_exp, monsterLevel, level, floor),
                MonsterRewardRules.ScaleForLevelGap(_jp, monsterLevel, level));
        }

        var part = Weight(index) * MonsterRewardRules.LevelGapFactor(monsterLevel, level);
        return (Math.Max(Math.Max(1, floor), RateMath.ScaleRandom(_exp, part, random)),
            RateMath.ScaleRandom(_jp, part, random));
    }
}
