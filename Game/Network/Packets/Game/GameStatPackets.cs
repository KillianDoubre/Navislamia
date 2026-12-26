using System;
using System.Buffers.Binary;
using System.Text;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Network.Packets.Game;

public enum StatInfoType : byte
{
    Total = 0,
    ByItem = 1
}

public static class GameStatPackets
{
    private const int HeaderSize = 7;

    /// <summary>
    /// <c>TS_SC_HPMP</c> (509): a unit's vitals as the reference broadcasts them to the players around it
    /// (NGemity <c>Messages::BroadcastHPMPMessage</c>). 36 bytes at Epic 7.3: handle, add_hp, hp, max_hp,
    /// add_mp, mp, max_mp (all int32 from EPIC_4_1) and need_to_display.
    /// </summary>
    public static byte[] BuildHpMp(uint handle, int addHp, int hp, int maxHp, int addMp, int mp, int maxMp,
        bool display = false)
    {
        var packet = new byte[HeaderSize + 29];
        var span = packet.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), (ushort)GamePackets.TM_SC_HPMP);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(7, 4), handle);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(11, 4), addHp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(15, 4), hp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(19, 4), maxHp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(23, 4), addMp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(27, 4), mp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(31, 4), maxMp);
        packet[35] = display ? (byte)1 : (byte)0;
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildRegenHpMp(uint handle, int hpGain, int mpGain, int hp, int mp)
    {
        var packet = new byte[HeaderSize + 20];
        var span = packet.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), (ushort)GamePackets.TM_SC_REGEN_HPMP);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(7, 4), handle);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(11, 4), hpGain);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(15, 4), mpGain);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(19, 4), hp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(23, 4), mp);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildStatInfo(uint handle, StatBlock stats, StatInfoType type)
    {
        const int baseCount = 8;
        const int attribCount = 34;
        const int payload = 4 + baseCount * 2 + attribCount * 2 + 1;
        var total = HeaderSize + payload;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_STAT_INFO);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), handle);

        var baseStats = new[]
        {
            (short)stats.StatId,
            (short)stats.Strength, (short)stats.Vitality, (short)stats.Dexterity, (short)stats.Agility,
            (short)stats.Intelligence, (short)stats.Wisdom, (short)stats.Luck
        };

        var attributes = new[]
        {
            (short)stats.Critical, (short)stats.CriticalPower,
            (short)stats.AttackPointRight, (short)stats.AttackPointLeft,
            (short)stats.Defence, (short)stats.BlockDefence,
            (short)stats.MagicPoint, (short)stats.MagicDefence,
            (short)stats.AccuracyRight, (short)stats.AccuracyLeft,
            (short)stats.MagicAccuracy, (short)stats.Avoid, (short)stats.MagicAvoid,
            (short)stats.BlockChance, (short)stats.MoveSpeed,
            (short)stats.AttackSpeed, (short)stats.AttackRange, (short)stats.MaxWeight,
            (short)stats.CastingSpeed, (short)stats.CoolTimeSpeed, (short)stats.ItemChance,
            (short)stats.HpRegenPercentage, (short)stats.HpRegenPoint,
            (short)stats.MpRegenPercentage, (short)stats.MpRegenPoint,
            (short)stats.PerfectBlock,
            (short)stats.MagicalDefIgnore, (short)stats.MagicalDefIgnoreRatio,
            (short)stats.PhysicalDefIgnore, (short)stats.PhysicalDefIgnoreRatio,
            (short)stats.MagicalPenetration, (short)stats.MagicalPenetrationRatio,
            (short)stats.PhysicalPenetration, (short)stats.PhysicalPenetrationRatio
        };

        var o = 11;
        foreach (var v in baseStats)
        {
            BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(o, 2), v);
            o += 2;
        }

        foreach (var v in attributes)
        {
            BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(o, 2), v);
            o += 2;
        }

        p[o] = (byte)type;

        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildProperty(uint handle, string name, long value)
    {
        const int nameSize = 16;
        const int payload = 4 + 1 + nameSize + 8 + 1;
        var total = HeaderSize + payload;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_PROPERTY);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), handle);

        p[11] = 1;

        var nameBytes = Encoding.ASCII.GetBytes(name);
        var len = Math.Min(nameBytes.Length, nameSize - 1);
        nameBytes.AsSpan(0, len).CopyTo(s.Slice(12, len));

        BinaryPrimitives.WriteInt64LittleEndian(s.Slice(28, 8), value);
        p[36] = 0;

        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildStringProperty(uint handle, string name, string value)
    {
        const int nameSize = 16;
        const int stringOffset = HeaderSize + 4 + 1 + nameSize + 8;
        // The bytes of the client's code page, as they came: the chat macros of client_info keep their accents.
        var valueBytes = Encoding.Latin1.GetBytes(value ?? string.Empty);
        var packet = new byte[stringOffset + valueBytes.Length + 1];
        var span = packet.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), (uint)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), (ushort)GamePackets.TM_SC_PROPERTY);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(HeaderSize, 4), handle);

        var nameBytes = Encoding.ASCII.GetBytes(name);
        nameBytes.AsSpan(0, Math.Min(nameBytes.Length, nameSize - 1)).CopyTo(span.Slice(12, nameSize));
        valueBytes.CopyTo(span.Slice(stringOffset, valueBytes.Length));

        WriteChecksum(packet);
        return packet;
    }

    public static bool TryReadSetProperty(ReadOnlySpan<byte> packet, out string name, out string value)
    {
        const int nameOffset = HeaderSize;
        const int nameSize = 16;
        const int valueOffset = nameOffset + nameSize;
        name = string.Empty;
        value = string.Empty;

        if (packet.Length < valueOffset + 1)
        {
            return false;
        }

        name = ReadNullTerminated(packet.Slice(nameOffset, nameSize));
        value = ReadNullTerminated(packet.Slice(valueOffset));
        return name.Length > 0;
    }

    private static string ReadNullTerminated(ReadOnlySpan<byte> value)
    {
        var terminator = value.IndexOf((byte)0);
        return Encoding.Latin1.GetString(terminator >= 0 ? value.Slice(0, terminator) : value);
    }

    private static void WriteChecksum(byte[] p)
    {
        byte c = 0;
        for (var i = 0; i < 6; i++) c += p[i];
        p[6] = c;
    }
}
