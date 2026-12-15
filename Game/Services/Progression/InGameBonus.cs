using System;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Progression;

/// <summary>
/// The EXP parts of the player's active states, <c>EF_AMP_AND_INC_ITEM_CHANCE</c> (201; the Grace, 314101):
/// <c>m_fEXPMod += v2 + v3 × level</c> (<c>StructCreature::applyState</c>, <c>CalculateStat.cpp:2808</c>) and
/// <c>m_fActiveSummonExpAmp += v4 + v5 × level</c> (<c>StructPlayer::applyState</c>, <c>:3108</c>). The first is the
/// <c>BONUS_IN_GAME</c> share of a kill (<c>getInGameBonus</c>), the second what an active creature gets on top of the
/// gain (<c>distributeExpToSummons</c>, <c>input.exp × m_fActiveSummonExpAmp</c>, 1 without a state).
/// </summary>
public static class InGameBonus
{
    public readonly record struct Rates(decimal ExpMod, decimal ActiveSummonExpAmp);

    public static Rates From(ConnectionInfo info, IStateCatalog states)
    {
        if (states is null) return default;
        ActiveBuff[] active;
        lock (info.BuffLock)
        {
            if (info.ActiveBuffs.Count == 0) return default;
            active = info.ActiveBuffs.ToArray();
        }

        decimal exp = 0, summon = 0;
        foreach (var buff in active)
        {
            var rule = states.GetRule(buff.StateId);
            if (rule.EffectType != StateCatalog.AmpAndIncItemChance || rule.Values is not { Length: >= 6 } v) continue;
            exp += v[2] + v[3] * buff.StateLevel;
            summon += v[4] + v[5] * buff.StateLevel;
        }

        return new Rates(exp, summon);
    }
}
