using System;
using System.Collections.Generic;
using System.Linq;

namespace Navislamia.Game.Services.Progression;

public readonly record struct BonusReward(long Exp, long Jp, int Stamina);

/// <summary>A line of <c>TS_SC_BONUS_EXP_JP</c>: <c>StructPlayer::BONUS_TYPE</c>, its rate in percent, the EXP and JP it added.</summary>
public readonly record struct BonusLine(int Type, int RatePercent, long Exp, long Jp);

public static class MonsterRewardBonuses
{
    /// <summary><c>StructPlayer::BONUS_TYPE</c> (<c>StructPlayer.h:1464-1471</c>).</summary>
    public const int BonusPcBang = 0, BonusStamina = 1, BonusPremiumPcBang = 2, BonusInGame = 5;

    // DungeonLoader uses the seamless cell and g_fMapLength (16384 world units).
    public static bool InDungeon(float x, float y) => float.IsFinite(x) && float.IsFinite(y)
        && ProgressionResources.Official.DungeonCells.Any(c => x >= c.X * 16384f && x < (c.X + 1) * 16384f
            && y >= c.Y * 16384f && y < (c.Y + 1) * 16384f);

    public static double StaminaRatio(int level)
    {
        level = Math.Clamp(level, 1, 300);
        return (int)(level * 2.4 + Math.Pow(level, 1.46) + level * level * .1 + 2) * .00055;
    }

    /// <param name="inGameRate"><c>m_fEXPMod</c>: the states' share (<c>getInGameBonus</c>), added like the stamina's.</param>
    /// <param name="pcBangMode">1 ally, 2 premium: which <c>BONUS_TYPE</c> the PC bang line carries.</param>
    public static BonusReward Apply(long exp, long jp, int stamina, int level, decimal staminaRate,
        bool inDungeon, decimal dungeonRate, bool staminaSave = false, decimal pcBangRate = 0, decimal inGameRate = 0,
        int pcBangMode = 0) =>
        Apply(exp, jp, stamina, level, staminaRate, inDungeon, dungeonRate, out _, staminaSave, pcBangRate, inGameRate,
            pcBangMode);

    /// <param name="lines">What <c>setBonusMsg</c> records for <c>TS_SC_BONUS_EXP_JP</c> (1004): one line per bonus.</param>
    public static BonusReward Apply(long exp, long jp, int stamina, int level, decimal staminaRate,
        bool inDungeon, decimal dungeonRate, out IReadOnlyList<BonusLine> lines, bool staminaSave = false,
        decimal pcBangRate = 0, decimal inGameRate = 0, int pcBangMode = 0)
    {
        exp = Math.Max(0, exp); jp = Math.Max(0, jp); stamina = Math.Max(0, stamina);
        // StructPlayer::AddExp: the PC bang bonus joins the gain first (getPCBangBonus), the stamina bonus and the
        // in-game one (getInGameBonus, m_fEXPMod) are then shares of that larger gain, while the stamina cost stays
        // the plain gain's (gain_exp).
        var cost = exp / StaminaRatio(level);
        var bonus = inDungeon ? Math.Clamp(dungeonRate, 0, 1000) : 0;
        var staminaShare = staminaSave || stamina >= cost ? Math.Clamp(staminaRate, 0, 1000) : 0;
        var inGame = Math.Clamp(inGameRate, 0, 1000);
        bonus += staminaShare + inGame;
        var remaining = staminaSave ? stamina : Math.Max(0, stamina - (int)Math.Min(int.MaxValue, cost));
        var pcBangShare = Math.Clamp(pcBangRate, 0, 1000);
        var pcBang = 1 + pcBangShare;
        long Add(long value) => (long)Math.Min(long.MaxValue, Math.Floor(value * pcBang * (1 + bonus)));
        long Share(long value, decimal rate) => (long)Math.Min(long.MaxValue, Math.Floor(value * rate));

        var found = new List<BonusLine>(3);
        if (pcBangShare > 0 && (exp > 0 || jp > 0))
            found.Add(new BonusLine(pcBangMode == 2 ? BonusPremiumPcBang : BonusPcBang, (int)(pcBangShare * 100),
                Share(exp, pcBangShare), Share(jp, pcBangShare)));
        if (staminaShare > 0 && (exp > 0 || jp > 0))
            found.Add(new BonusLine(BonusStamina, (int)(staminaShare * 100), Share(exp, pcBang * staminaShare),
                Share(jp, pcBang * staminaShare)));
        if (inGame > 0 && (exp > 0 || jp > 0))
            found.Add(new BonusLine(BonusInGame, (int)(inGame * 100), Share(exp, pcBang * inGame), Share(jp, pcBang * inGame)));

        lines = found;
        return new BonusReward(Add(exp), Add(jp), remaining);
    }

    /// <summary>
    /// <c>StructPlayer::getPCBangBonus</c>: the share an ally (1) or premium (2) PC bang adds to EXP and JP, 0 for
    /// none (<c>GameRule::PCBANG_*</c>).
    /// </summary>
    public static decimal PcBangRate(int mode, decimal allyRate, decimal premiumRate) => mode switch
    {
        1 => allyRate,
        2 => premiumRate,
        _ => 0
    };
}
