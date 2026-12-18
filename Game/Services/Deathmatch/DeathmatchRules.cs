using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services.ReturnPoints;

namespace Navislamia.Game.Services.Deathmatch;

/// <summary>Where the player stands when it asks to enter, as <c>onInstanceGameEnter</c> judges it.</summary>
public readonly record struct DeathmatchEntrySituation(bool InWorld, bool InDeathmatch = false, bool InHuntaholic = false,
    bool InSecretDungeon = false, bool InInstanceDungeon = false, bool InSiegeOrRaid = false, bool InAbaddon = false,
    bool Alive = true);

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

    /// <summary><c>LOCATION_SECRET_DUNGEON</c>, <c>LOCATION_INSTANCE_DUNGEON</c> and <c>LOCATION_ID_ABADON</c>.</summary>
    public const short SecretDungeonLocationType = 12;
    public const short InstanceDungeonLocationType = 14;
    public const int AbaddonLocationId = 110900;

    /// <summary>Script flags on <c>Characters.FlagList</c> holding the character's persistent Deathmatch counts.</summary>
    public const string KillFlag = "kill";
    public const string DeathFlag = "dead";

    /// <summary>Script flags holding where the character entered an instance game from.</summary>
    public const string EntryXFlag = "hx";
    public const string EntryYFlag = "hy";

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

    /// <summary>
    /// The refusals of <c>onInstanceGameEnter</c>, in its order. The PK mode is not one of them: the entry is accepted
    /// and the mode is cut on arrival, the arena being no PK field.
    /// </summary>
    public static ResultCode CheckEnter(DeathmatchEntrySituation from, int deathmatchType, int level,
        IDeathmatchCatalog catalog)
    {
        if (!from.InWorld) return ResultCode.NotExist;
        if (from.InDeathmatch) return ResultCode.NotActableInDeathmatch;
        if (from.InHuntaholic) return ResultCode.NotActableInHuntaholic;
        if (from.InSecretDungeon) return ResultCode.NotActableInSecretDungeon;
        if (from.InInstanceDungeon) return ResultCode.NotActableInInstanceDungeon;
        if (from.InSiegeOrRaid) return ResultCode.NotActableInSiegeOrRaid;
        if (from.InAbaddon) return ResultCode.PKLimit;
        if (!IsDeathmatchType(deathmatchType)) return ResultCode.InvalidArgument;
        if (!from.Alive) return ResultCode.NotActable;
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

    /// <summary>Official <c>@9244</c> kill notice, read around the loser.</summary>
    public static string KillAnnouncement(string winnerName, string loserName) =>
        $"@9244\v#@winner_name@#\v{winnerName}\v#@loser_name@#\v{loserName}";

    /// <summary>Reads <c>kill</c> and <c>dead</c> from <c>Characters.FlagList</c>.</summary>
    public static (int Kills, int Deaths) ReadScores(IReadOnlyList<string> flags) =>
        (Math.Max(0, ReadFlag(flags, KillFlag)), Math.Max(0, ReadFlag(flags, DeathFlag)));

    /// <summary>Writes <c>kill</c> and <c>dead</c> into <c>Characters.FlagList</c>, preserving every other flag.</summary>
    public static string[] WriteScores(IReadOnlyList<string> flags, int kills, int deaths) =>
    [
        .. Without(flags, KillFlag, DeathFlag),
        $"{KillFlag}:{Math.Max(0, kills)}",
        $"{DeathFlag}:{Math.Max(0, deaths)}"
    ];

    /// <summary>
    /// Reads where the character entered from (<c>GetPositionOnEnterInstanceGame</c>): as for the return point, a missing
    /// or zero coordinate is none.
    /// </summary>
    public static bool TryReadEntry(IReadOnlyList<string> flags, out ReturnPoint entry)
    {
        entry = new ReturnPoint(ReadFlag(flags, EntryXFlag), ReadFlag(flags, EntryYFlag));
        return entry.X != 0 && entry.Y != 0;
    }

    /// <summary>Writes <c>hx</c> and <c>hy</c>, or removes them when <paramref name="entry"/> is null, preserving every other flag.</summary>
    public static string[] WriteEntry(IReadOnlyList<string> flags, ReturnPoint? entry)
    {
        var others = Without(flags, EntryXFlag, EntryYFlag);
        return entry is { } point
            ? [.. others, $"{EntryXFlag}:{point.X}", $"{EntryYFlag}:{point.Y}"]
            : [.. others];
    }

    private static int ReadFlag(IReadOnlyList<string> flags, string name)
    {
        var result = 0;
        foreach (var flag in flags ?? [])
        {
            if (Is(flag, name)
                && int.TryParse(flag.AsSpan(name.Length + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                result = value;
            }
        }

        return result;
    }

    private static IEnumerable<string> Without(IReadOnlyList<string> flags, string first, string second) =>
        (flags ?? []).Where(flag => !Is(flag, first) && !Is(flag, second));

    private static bool Is(string flag, string name) =>
        flag is not null && flag.Length > name.Length && flag[name.Length] == ':' && flag.StartsWith(name, StringComparison.Ordinal);
}
