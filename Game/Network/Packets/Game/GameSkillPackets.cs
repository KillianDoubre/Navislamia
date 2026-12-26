using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Packets.Game;

public enum SkillPacketType : byte
{
    Fire = 0,
    Casting = 1,
    CastingUpdate = 2,
    Cancel = 3,
    RegionFire = 4,
    Complete = 5
}

public enum SkillHitType : byte
{
    Damage = 0,
    MagicDamage = 1,

    /// <summary>The damage record, then where the target is pushed to (<c>x</c>, <c>y</c>, <c>speed</c>, <c>knock_back_time</c>).</summary>
    DamageWithKnockBack = 2,

    /// <summary>An outcome without an amount: <c>bResult</c> and a <see cref="SkillResultType"/>.</summary>
    Result = 10,
    AddHp = 20,
    AddMp = 21,
    AddHpMpSp = 22,

    /// <summary>
    /// <c>SHT_REBIRTH</c>: <c>TS_SC_SKILL__HIT_REBIRTH</c> = target_hp, nIncHP, nIncMP, nRecoveryEXP, target_mp,
    /// every field int32 at Epic 7.3 (rzu <c>TS_SC_SKILL.h</c>, <c>target_mp</c> int32 from EPIC_7_1).
    /// </summary>
    Rebirth = 23,

    /// <summary>The caster's charge: <c>bResult</c>, <c>x</c>, <c>y</c>, <c>face</c>, <c>speed</c>.</summary>
    Rush = 30,
    ChainDamage = 40,
    ChainMagicDamage = 41,
    ChainHeal = 42
}

/// <summary><c>SkillResult::SuccessType</c>, the second field of a <see cref="SkillHitType.Result"/>.</summary>
public enum SkillResultType
{
    AddState = 10,
    RemoveState = 11,
    AddHate = 12,
    TurnOn = 21,
    TurnOff = 22,
    SummonDead = 30,
    TargetDead = 31,
    CreateItem = 40,
    RespawnMonster = 41
}

/// <summary>
/// One <c>TS_SC_SKILL__HIT_DETAILS</c>. <see cref="TargetStat"/> is the target's value after the effect
/// and <see cref="IncStat"/> the amount applied.
/// </summary>
/// <remarks>
/// The two payloads differ: <c>SHT_ADD_HP</c> carries <c>HIT_ADD_STAT</c> (two int32), while
/// <c>SHT_DAMAGE</c> carries <c>HIT_DAMAGE_INFO</c> (<c>target_hp</c>, <c>damage_type</c>, <c>damage</c>,
/// <c>flag</c>, then seven uint16 of elemental damage). Both fit the fixed 45-byte stride. <see cref="Flag"/>
/// holds <see cref="Services.HitFlags"/> (<c>ATTACK_INFO__FLAG</c>); <see cref="GameSkillPackets.BuildSkill"/>
/// maps it to <c>HIT_DAMAGE_INFO.flag</c> via <see cref="GameSkillPackets.ToSkillDamageFlag"/>.
/// </remarks>
public readonly record struct SkillHit(SkillHitType Type, uint TargetHandle, int TargetStat, int IncStat,
    byte Flag = 0, int IncMp = 0, int RecoveryExp = 0, int TargetMp = 0, byte ElementalType = 0,
    float X = 0, float Y = 0, float Face = 0, byte Speed = 0, uint KnockBackTime = 0, uint From = 0)
{
    /// <summary>A hit with no amount: whether it took, and what it did.</summary>
    public static SkillHit Outcome(uint target, bool success, SkillResultType type) =>
        new(SkillHitType.Result, target, success ? 1 : 0, (int)type);
}

/// <summary>
/// <c>TS_SC_SKILL</c> (401) and <c>TS_SC_STATE</c> (505), Epic 7.3 layouts.
/// </summary>
/// <remarks>
/// At Epic 7.3 <c>hp_cost</c>, <c>mp_cost</c> and <c>caster_mp</c> are int32; the int16 variant the
/// reference emulator writes is the <c>&lt; EPIC_7_3</c> layout, the same version boundary as
/// <c>ATTACK_INFO</c>.
/// </remarks>
public static class GameSkillPackets
{
    private const int HeaderSize = 7;

    /// <summary>The union region after <c>type</c>: the FIRE header, or the cast fields, or padding.</summary>
    private const int UnionSize = 9;

    private const int SkillFixedSize = 41;

    /// <summary>
    /// Each hit occupies a fixed 45-byte stride, zero-filled then overwritten. rzu declares it as
    /// <c>_(pad)(45 * hits.size())</c> and the reference emulator implements it literally.
    /// </summary>
    private const int HitStride = 45;

    /// <summary>
    /// Converts <c>ATTACK_INFO__FLAG</c> (<see cref="Services.HitFlags"/>: 1=PerfectBlock, 2=Block, 4=Miss, 8=Critical)
    /// to <c>TS_SC_SKILL__HIT_DAMAGE_INFO.flag</c> (<c>SFrame.exe</c> @<c>0x55375f..0x553867</c>:
    /// 1=Critical, 2=Miss, 4=Block, 8=PerfectBlock).
    /// </summary>
    public static int ToSkillDamageFlag(byte hitFlags)
    {
        var result = 0;
        if ((hitFlags & 8) != 0) result |= 1; // Critical
        if ((hitFlags & 4) != 0) result |= 2; // Miss
        if ((hitFlags & 2) != 0) result |= 4; // Block
        if ((hitFlags & 1) != 0) result |= 8; // PerfectBlock
        return result;
    }

    public static byte[] BuildSkill(ushort skillId, byte skillLevel, uint caster, uint target,
        float x, float y, float z, byte layer, SkillPacketType type, int hpCost, int mpCost,
        int casterHp, int casterMp, uint castDelayTicks = 0, ushort errorCode = 0, SkillHit? hit = null,
        IReadOnlyList<SkillHit> hits = null, bool multiple = false, float range = 0, byte fireCount = 1)
    {
        hits ??= hit is { } single ? new[] { single } : Array.Empty<SkillHit>();
        var hitCount = hits.Count;
        if (hitCount > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(hits));
        var total = HeaderSize + SkillFixedSize + UnionSize + hitCount * HitStride;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_SKILL);

        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(7, 2), skillId);
        s[9] = skillLevel;
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(10, 4), caster);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(14, 4), target);
        BinaryPrimitives.WriteSingleLittleEndian(s.Slice(18, 4), x);
        BinaryPrimitives.WriteSingleLittleEndian(s.Slice(22, 4), y);
        BinaryPrimitives.WriteSingleLittleEndian(s.Slice(26, 4), z);
        s[30] = layer;
        s[31] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(32, 4), hpCost);
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(36, 4), mpCost);
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(40, 4), casterHp);
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(44, 4), casterMp);

        if (type is SkillPacketType.Casting or SkillPacketType.CastingUpdate or SkillPacketType.Complete)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(48, 4), castDelayTicks);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(52, 2), errorCode);
        }
        else if (type is SkillPacketType.Fire or SkillPacketType.RegionFire)
        {
            // FIRE: bMultiple @48, range @49, target_count @53, fire_count @54, hits @55.
            s[48] = multiple ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteSingleLittleEndian(s.Slice(49, 4), range);
            s[53] = (byte)Math.Min(byte.MaxValue, hits.Select(h => h.TargetHandle).Distinct().Count());
            s[54] = hitCount > 0 ? fireCount : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(55, 2), (ushort)hitCount);

            for (var i = 0; i < hitCount; i++)
            {
                var entry = hits[i];
                var record = s.Slice(HeaderSize + SkillFixedSize + UnionSize + i * HitStride, HitStride);
                record[0] = (byte)entry.Type;
                BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(1, 4), entry.TargetHandle);
                if (entry.Type is SkillHitType.Damage or SkillHitType.MagicDamage or SkillHitType.DamageWithKnockBack
                    or SkillHitType.ChainDamage or SkillHitType.ChainMagicDamage)
                {
                    // HIT_DAMAGE_INFO: target_hp, damage_type, damage, flag, elemental_damage[7].
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(5, 4), entry.TargetStat);
                    record[9] = entry.ElementalType;
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(10, 4), entry.IncStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(14, 4), ToSkillDamageFlag(entry.Flag));
                    if (entry.Type == SkillHitType.DamageWithKnockBack)
                    {
                        BinaryPrimitives.WriteSingleLittleEndian(record.Slice(32, 4), entry.X);
                        BinaryPrimitives.WriteSingleLittleEndian(record.Slice(36, 4), entry.Y);
                        record[40] = entry.Speed;
                        BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(41, 4), entry.KnockBackTime);
                    }
                    else if (entry.Type is SkillHitType.ChainDamage or SkillHitType.ChainMagicDamage)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(32, 4), entry.From);
                    }
                }
                else if (entry.Type == SkillHitType.Result)
                {
                    // HIT_RESULT: bResult, success_type.
                    record[5] = entry.TargetStat != 0 ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(6, 4), entry.IncStat);
                }
                else if (entry.Type == SkillHitType.Rush)
                {
                    // HIT_RUSH: bResult, x, y, face, speed.
                    record[5] = entry.TargetStat != 0 ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteSingleLittleEndian(record.Slice(6, 4), entry.X);
                    BinaryPrimitives.WriteSingleLittleEndian(record.Slice(10, 4), entry.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(record.Slice(14, 4), entry.Face);
                    record[18] = entry.Speed;
                }
                else if (entry.Type == SkillHitType.ChainHeal)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(5, 4), entry.TargetStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(9, 4), entry.IncStat);
                    BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(13, 4), entry.From);
                }
                else if (entry.Type == SkillHitType.AddHpMpSp)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(5, 4), entry.TargetStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(9, 4), entry.TargetMp);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(13, 4), entry.IncStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(17, 4), entry.IncMp);
                    // nIncSP @21 stays zero.
                }
                else if (entry.Type == SkillHitType.Rebirth)
                {
                    // HIT_REBIRTH: target_hp, nIncHP, nIncMP, nRecoveryEXP, target_mp.
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(5, 4), entry.TargetStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(9, 4), entry.IncStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(13, 4), entry.IncMp);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(17, 4), entry.RecoveryExp);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(21, 4), entry.TargetMp);
                }
                else
                {
                    // HIT_ADD_STAT: target_stat, nIncStat.
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(5, 4), entry.TargetStat);
                    BinaryPrimitives.WriteInt32LittleEndian(record.Slice(9, 4), entry.IncStat);
                }
            }
        }

        // States travel in TS_SC_STATE; an empty ground FIRE can still carry its radius.
        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildAura(uint caster, ushort skillId, bool status)
    {
        const int payload = 4 + 2 + 1;
        var total = HeaderSize + payload;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_AURA);

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), caster);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(11, 2), skillId);
        s[13] = status ? (byte)1 : (byte)0;

        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildState(uint handle, ushort stateHandle, uint stateCode, ushort stateLevel,
        uint endTick, uint startTick, int stateValue = 0, string text = null)
    {
        const int payload = 4 + 2 + 4 + 2 + 4 + 4 + 4 + 32;
        var total = HeaderSize + payload;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_STATE);

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), handle);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(11, 2), stateHandle);
        // state_level sits AFTER state_code at this epic; rzu only moves it before from 9.5.2.
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(13, 4), stateCode);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(17, 2), stateLevel);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(19, 4), endTick);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(23, 4), startTick);
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(27, 4), stateValue);
        // state_string_value: the name and the enhancement of the creature whose form is taken. Its last byte stays 0.
        if (text is not null)
        {
            for (var i = 0; i < Math.Min(text.Length, 31); i++) s[31 + i] = text[i] < 128 ? (byte)text[i] : (byte)'?';
        }

        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildStateRemoval(uint handle, ushort stateHandle, uint stateCode)
    {
        return BuildState(handle, stateHandle, stateCode, 0, 0, 0);
    }

    private static void WriteChecksum(byte[] p)
    {
        byte c = 0;
        for (var i = 0; i < 6; i++) c += p[i];
        p[6] = c;
    }
}
