using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services.Deathmatch;

/// <summary>A buff saved on entering Deathmatch so it can be restored when leaving (<c>RestoreStatesOnLeaveInstanceGame</c>).</summary>
public readonly record struct SavedDeathmatchBuff(int StateId, int StateLevel, uint RemainingTicks, bool Infinite);

/// <summary>The pure Deathmatch rules: <c>StructPlayer::PendWarpToDeathmatch</c>, <c>ResurrectByDeathmatch</c>, <c>deathmatch.lua</c>.</summary>
public static class DeathmatchRules
{
    public const int RankedType = 1;
    public const int FreeType = 2;

    public const int RankedWarpSkill = 64816;
    public const int FreeWarpSkill = 64817;
    public const int ExitSkill = 64827;
    public const int HealTreeSkill = 64815;

    /// <summary><c>PROTECTING_FORCE_OF_BEGINNING</c> (state 201085, 20 s): spawn protection on enter and Deathmatch resurrection.</summary>
    public const int ProtectingStateId = 201085;
    public const uint ProtectingDurationTicks = 2000u;

    /// <summary><c>deathmatch.lua</c>: killer recovers 30% of max HP and MP on a kill.</summary>
    public const float KillHealRatio = 0.30f;

    /// <summary><c>WorldLocation.LocationType</c> for Deathmatch arenas (120500–120504, 120600–120604).</summary>
    public const short LocationType = 11;

    /// <summary>Script flags on <c>Characters.FlagList</c> holding the character's persistent Deathmatch counts.</summary>
    public const string KillFlag = "kill";
    public const string DeathFlag = "dead";

    /// <summary>Single layer 0 for now; channel overflow can be plugged here without changing callers.</summary>
    public static byte ProperLayer(DeathmatchZone zone) => 0;

    public static bool IsDeathmatchType(int instanceGameType) => instanceGameType is RankedType or FreeType;

    public static bool IsWarpSkill(int skillId) => skillId is RankedWarpSkill or FreeWarpSkill;

    public static int WarpSkillFor(int deathmatchType) => deathmatchType switch
    {
        RankedType => RankedWarpSkill,
        FreeType => FreeWarpSkill,
        _ => 0
    };

    public static int TypeOfWarpSkill(int skillId) => skillId switch
    {
        RankedWarpSkill => RankedType,
        FreeWarpSkill => FreeType,
        _ => 0
    };

    public static DeathmatchPoint PickSpawn(DeathmatchZone zone, Random random)
    {
        if (zone?.Spawns is not { Length: > 0 } spawns)
        {
            return default;
        }

        return spawns[(random ?? Random.Shared).Next(spawns.Length)];
    }

    public static ResultCode CheckEnter(uint characterHandle, int characterHp, bool inHuntaholic, bool inDeathmatch,
        bool pkOn, int deathmatchType, int level, IDeathmatchCatalog catalog)
    {
        if (characterHandle == 0) return ResultCode.NotExist;
        if (characterHp <= 0) return ResultCode.NotActable;
        if (inHuntaholic) return ResultCode.NotActableInHuntaholic;
        if (inDeathmatch) return ResultCode.NotActableInDeathmatch;
        if (pkOn) return ResultCode.PKLimit;
        if (!IsDeathmatchType(deathmatchType)) return ResultCode.InvalidArgument;
        if (catalog is null || !catalog.TryGetZone(deathmatchType, level, out _)) return ResultCode.NotEnoughLevel;
        return ResultCode.Success;
    }

    /// <summary>Whether the player currently carries <see cref="ProtectingStateId"/> (201085).</summary>
    public static bool HasProtection(ConnectionInfo info)
    {
        if (info is null) return false;
        lock (info.BuffLock)
        {
            return info.ActiveBuffs.Any(buff => buff.StateId == ProtectingStateId);
        }
    }

    /// <summary>Whether <paramref name="timeType"/> forbids casting/applying the state inside Deathmatch (bit 11).</summary>
    public static bool IsStateBlockedInDeathmatch(StateTimeType timeType) =>
        (timeType & StateTimeType.NotActableOnDeathmatch) != 0;

    /// <summary>Whether a state is kept on entering Deathmatch (bit 10).</summary>
    public static bool IsKeptOnEnter(StateTimeType timeType) =>
        (timeType & StateTimeType.NotErasableOnEnterDeathmatch) != 0;

    /// <summary>Whether a state is erased on quitting Deathmatch (bit 9).</summary>
    public static bool IsErasedOnQuit(StateTimeType timeType) =>
        (timeType & StateTimeType.EraseOnQuitDeathmatch) != 0;

    /// <summary>30% heal on kill, bounded by missing HP/MP.</summary>
    public static int KillHeal(int current, float max) =>
        Math.Clamp((int)(max * KillHealRatio), 0, Math.Max(0, (int)max - current));

    /// <summary>Official <c>@9244</c> kill notice sent to the Deathmatch region.</summary>
    public static string KillAnnouncement(string winnerName, string loserName) =>
        $"@9244\v#@winner_name@#\v{winnerName}\v#@loser_name@#\v{loserName}";

    /// <summary>Reads <c>kill</c> and <c>dead</c> from <c>Characters.FlagList</c>.</summary>
    public static (int Kills, int Deaths) ReadScores(IReadOnlyList<string> flags)
    {
        if (flags is null) return (0, 0);
        int kills = 0, deaths = 0;
        foreach (var flag in flags)
        {
            if (string.IsNullOrEmpty(flag)) continue;
            var sep = flag.IndexOf(':');
            if (sep <= 0 || sep == flag.Length - 1) continue;
            var name = flag.AsSpan(0, sep);
            if (!int.TryParse(flag.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            if (name.Equals(KillFlag, StringComparison.Ordinal)) kills = Math.Max(0, value);
            else if (name.Equals(DeathFlag, StringComparison.Ordinal)) deaths = Math.Max(0, value);
        }

        return (kills, deaths);
    }

    /// <summary>Writes <c>kill</c> and <c>dead</c> into <c>Characters.FlagList</c>, preserving every other flag.</summary>
    public static string[] WriteScores(IReadOnlyList<string> flags, int kills, int deaths)
    {
        var result = new List<string>((flags?.Count ?? 0) + 2);
        if (flags is not null)
        {
            foreach (var flag in flags)
            {
                if (flag is not null
                    && (flag.StartsWith(KillFlag + ":", StringComparison.Ordinal)
                        || flag.StartsWith(DeathFlag + ":", StringComparison.Ordinal)))
                {
                    continue;
                }

                result.Add(flag);
            }
        }

        result.Add($"{KillFlag}:{Math.Max(0, kills)}");
        result.Add($"{DeathFlag}:{Math.Max(0, deaths)}");
        return result.ToArray();
    }
}
