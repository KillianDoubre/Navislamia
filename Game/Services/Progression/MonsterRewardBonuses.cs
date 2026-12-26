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
    public const int BonusPcBang = 0, BonusStamina = 1, BonusPremiumPcBang = 2, BonusSummonStamina = 3, BonusSuperSave = 4,
        BonusInGame = 5;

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

    /// <param name="lines">What <c>setBonusMsg</c> records for <c>TS_SC_BONUS_EXP_JP</c> (1004): one line per bonus, in
    /// <c>AddExp</c>'s order (PC bang, stamina, growth potion, in game). The creature cracker's line (3) comes after,
    /// from <c>distributeExpToSummons</c>: the caller adds it.</param>
    /// <param name="superSave"><c>m_bSuperSave</c>: a growth potion state inside its level range (<see cref="ExpSavers"/>).</param>
    /// <param name="superSaveRate"><c>GameRule::fSuperSaveBonusRate</c> (2.0).</param>
    /// <param name="staminaInPremiumPcBang"><c>GameRule::bApplyStaminaBonusInPremiumPCBang</c> (false): without it a
    /// premium PC bang skips the whole stamina step, bonus and cost alike.</param>
    public static BonusReward Apply(long exp, long jp, int stamina, int level, decimal staminaRate,
        bool inDungeon, decimal dungeonRate, out IReadOnlyList<BonusLine> lines, bool staminaSave = false,
        decimal pcBangRate = 0, decimal inGameRate = 0, int pcBangMode = 0, bool superSave = false,
        decimal superSaveRate = 2m, bool staminaInPremiumPcBang = false)
    {
        exp = Math.Max(0, exp); jp = Math.Max(0, jp); stamina = Math.Max(0, stamina);
        // StructPlayer::AddExp: the PC bang bonus joins the gain first (getPCBangBonus), the stamina, growth potion and
        // in-game bonuses (getStaminaBonus, getSuperSaveBonus, getInGameBonus) are then shares of that larger gain,
        // while the stamina cost stays the plain gain's (gain_exp).
        var cost = exp / StaminaRatio(level);
        var bonus = inDungeon ? Math.Clamp(dungeonRate, 0, 1000) : 0;
        // getStaminaBonus: a premium PC bang skips the stamina step unless bApplyStaminaBonusInPremiumPCBang.
        var staminaStep = pcBangMode != 2 || staminaInPremiumPcBang;
        var staminaShare = staminaStep && (staminaSave || stamina >= cost) ? Math.Clamp(staminaRate, 0, 1000) : 0;
        // getSuperSaveBonus: apart from the stamina system, PC bang or not.
        var superSaveShare = superSave ? Math.Clamp(superSaveRate, 0, 1000) : 0;
        var inGame = Math.Clamp(inGameRate, 0, 1000);
        bonus += staminaShare + superSaveShare + inGame;
        var remaining = staminaSave || !staminaStep ? stamina : Math.Max(0, stamina - (int)Math.Min(int.MaxValue, cost));
        var pcBangShare = Math.Clamp(pcBangRate, 0, 1000);
        var pcBang = 1 + pcBangShare;
        long Add(long value) => (long)Math.Min(long.MaxValue, Math.Floor(value * pcBang * (1 + bonus)));
        long Share(long value, decimal rate) => (long)Math.Min(long.MaxValue, Math.Floor(value * rate));

        var found = new List<BonusLine>(4);
        if (exp > 0 || jp > 0)
        {
            if (pcBangShare > 0)
                found.Add(new BonusLine(pcBangMode == 2 ? BonusPremiumPcBang : BonusPcBang, (int)(pcBangShare * 100),
                    Share(exp, pcBangShare), Share(jp, pcBangShare)));
            if (staminaShare > 0)
                found.Add(new BonusLine(BonusStamina, (int)(staminaShare * 100), Share(exp, pcBang * staminaShare),
                    Share(jp, pcBang * staminaShare)));
            if (superSaveShare > 0)
                found.Add(new BonusLine(BonusSuperSave, (int)(superSaveShare * 100), Share(exp, pcBang * superSaveShare),
                    Share(jp, pcBang * superSaveShare)));
            if (inGame > 0)
                found.Add(new BonusLine(BonusInGame, (int)(inGame * 100), Share(exp, pcBang * inGame),
                    Share(jp, pcBang * inGame)));
        }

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
