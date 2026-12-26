using System;
using System.Linq;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services.Progression;

/// <summary><c>StructPlayer::SUMMON_STAMINA_SAVE_TYPE</c>: what the creature cracker state gives the active creatures.</summary>
public enum SummonStaminaSave
{
    None,
    WithoutPenalty,
    WithPenalty
}

/// <summary>
/// The <c>EF_MISC</c> states a kill reads (<c>StructPlayer::applyState</c>, <c>CalculateStat.cpp:3138-3181</c>, codes in
/// <c>StructMisc.h</c>): the stamina saver (<c>m_bStaminaSave</c>), the growth potion (<c>m_bSuperSave</c>, only inside its
/// level range) and the creature cracker (<c>m_eSummonStaminaSaveType</c>).
/// </summary>
public static class ExpSavers
{
    public const int StaminaSave = 4003, CrackerWithoutPenalty = 9923, CrackerWithPenalty = 9924;

    /// <summary>
    /// <c>SUPER_SAVE_0..4</c> and <c>GameRule::anSuperSaveLevelMin/MaxLimit</c>, read from the 2012-11 server's
    /// <c>.data</c> (<c>CaptainHerlockServer.exe</c> 0x4f63d8, next to <c>fSuperSaveBonusRate</c> = 2.0 and
    /// <c>fSummonStatminaSaveBonusRate</c> = 0.5). The 2015 source adds 4116 and 4119 (levels 151-180): neither the
    /// 2012 build nor the Epic 7 states have them.
    /// </summary>
    private static readonly (int State, int Min, int Max)[] SuperSaves =
    {
        (4102, 1, 130), (4110, 121, 140), (4111, 131, 150), (4112, 141, 160), (4113, 121, 160)
    };

    public readonly record struct Active(bool StaminaSave, bool SuperSave, SummonStaminaSave SummonSave);

    public static bool IsSuperSave(int stateId, int level) =>
        SuperSaves.Any(s => s.State == stateId && level >= s.Min && level <= s.Max);

    public static SummonStaminaSave SummonSaveOf(int stateId) => stateId switch
    {
        CrackerWithoutPenalty => SummonStaminaSave.WithoutPenalty,
        CrackerWithPenalty => SummonStaminaSave.WithPenalty,
        _ => SummonStaminaSave.None
    };

    /// <summary>
    /// <c>distributeExpToSummons</c>: without penalty every active creature takes the cracker's bonus, with penalty only
    /// one below its master's level.
    /// </summary>
    public static bool SummonTakesBonus(SummonStaminaSave save, int summonLevel, int masterLevel) =>
        save == SummonStaminaSave.WithoutPenalty || (save == SummonStaminaSave.WithPenalty && summonLevel < masterLevel);

    /// <summary>
    /// <c>nSummonStaminaSaveBonusEXP = result.exp × fSummonStatminaSaveBonusRate</c>, taken in <c>AddExp</c> before any
    /// bonus joins the gain, truncated.
    /// </summary>
    public static long SummonBonus(long exp, decimal rate) =>
        exp <= 0 || rate <= 0 ? 0 : (long)Math.Min(long.MaxValue, Math.Floor(exp * rate));

    /// <summary>The savers among the player's live states (an <c>EndTick</c> of 0 never ends).</summary>
    public static Active From(ConnectionInfo info)
    {
        bool staminaSave = false, superSave = false;
        var summonSave = SummonStaminaSave.None;
        lock (info.BuffLock)
        {
            foreach (var buff in info.ActiveBuffs)
            {
                if (buff.EndTick != 0 && unchecked((int)(buff.EndTick - ServerClock.Now)) <= 0) continue;
                staminaSave |= buff.StateId == StaminaSave;
                superSave |= IsSuperSave(buff.StateId, info.CharacterLevel);
                // 9923 and 9924 share duplicate group 26: at most one is ever active.
                if (SummonSaveOf(buff.StateId) is var save and not SummonStaminaSave.None) summonSave = save;
            }
        }

        return new Active(staminaSave, superSave, summonSave);
    }
}
