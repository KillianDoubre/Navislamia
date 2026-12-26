using System.Buffers.Binary;
using System.Text;

namespace Navislamia.LoadTest;

/// <summary>One record of <c>TM_SC_INVENTORY</c> (207), as far as a bot reads it.</summary>
public readonly record struct ItemRecord(uint Handle, int Code, long Uid, long Count, short Wear, int Index);

/// <summary>What <c>TM_SC_SKILL</c> (401) says: which stage of the cast, its error, and the creatures it hit.</summary>
public readonly record struct SkillEvent(int Skill, uint Caster, byte Stage, int CasterMp, ushort Error,
    (byte Type, uint Target, int TargetHp)[] Hits);

/// <summary>The skills, items, trades and gestures of the bots. Offsets are the server's, header included.</summary>
public static partial class Frames
{
    public const ushort RegionUpdate = 7;
    public const ushort RegionInfoAnswer = 11;
    public const ushort PutOn = 200;
    public const ushort PutOff = 201;
    public const ushort Drop = 203;
    public const ushort Take = 204;
    public const ushort DropResult = 205;
    public const ushort Inventory = 207;
    public const ushort Erase = 208;
    public const ushort EraseResult = 209;
    public const ushort MoveItem = 218;
    public const ushort SortBag = 219;
    public const ushort SwapSet = 223;
    public const ushort UseItem = 253;
    public const ushort DestroyItem = 254;
    public const ushort ItemCount = 255;
    public const ushort Trade = 280;
    public const ushort ItemWear = 287;
    public const ushort Skill = 400;
    public const ushort SkillAnswer = 401;
    public const ushort SkillList = 403;
    public const ushort Target = 511;
    public const ushort Regeneration = 516;
    public const ushort RegionInfo = 550;
    public const ushort EmotionAnswer = 1201;
    public const ushort Emotion = 1202;
    public const ushort Dialog = 3000;
    public const ushort Contact = 3002;

    public const byte WhisperChatType = 3;

    // The object kinds of an ENTER, @25.
    public const byte PlayerKind = 0, NpcKind = 1, ItemKind = 2, MonsterKind = 3;

    // The stages of a 401, @31.
    public const byte Fire = 0, Casting = 1, CastCancelled = 3, RegionFire = 4, CastComplete = 5;

    // The modes of a 280, @11.
    public const byte TradeRequest = 0, TradeAccept = 1, TradeBegin = 2, TradeCancel = 3, TradeReject = 4,
        TradeAddItem = 5, TradeFreeze = 7, TradeConfirm = 8, TradeProcess = 9;

    // ---- sent ----

    /// <summary>TM_CS_SKILL: skill u16 @7, caster @9, target @13, x/y/z @17, layer @29, level @30.</summary>
    public static byte[] SkillFrame(int skill, uint caster, uint target, float x, float y, byte level, byte layer = 0) =>
        Build(Skill, 24, p =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)skill);
            BinaryPrimitives.WriteUInt32LittleEndian(p[2..], caster);
            BinaryPrimitives.WriteUInt32LittleEndian(p[6..], target);
            BinaryPrimitives.WriteSingleLittleEndian(p[10..], x);
            BinaryPrimitives.WriteSingleLittleEndian(p[14..], y);
            p[22] = layer;
            p[23] = level;
        });

    /// <summary>TM_CS_PUTON_ITEM: position @7, item @8, target @12 (0 = the player).</summary>
    public static byte[] PutOnFrame(short position, uint item) => Build(PutOn, 9, p =>
    {
        p[0] = (byte)position;
        BinaryPrimitives.WriteUInt32LittleEndian(p[1..], item);
    });

    /// <summary>TM_CS_PUTOFF_ITEM: position @7, target @8.</summary>
    public static byte[] PutOffFrame(short position) => Build(PutOff, 5, p => p[0] = (byte)position);

    public static byte[] SwapSetFrame() => Build(SwapSet, 0);

    /// <summary>TM_CS_USE_ITEM: item @7, target @11, parameter[32].</summary>
    public static byte[] UseItemFrame(uint item, uint target) => Build(UseItem, 40, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p, item);
        BinaryPrimitives.WriteUInt32LittleEndian(p[4..], target);
    });

    /// <summary>TM_CS_DROP_ITEM: item @7, count i32 @11.</summary>
    public static byte[] DropFrame(uint item, int count) => Build(Drop, 8, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p, item);
        BinaryPrimitives.WriteInt32LittleEndian(p[4..], count);
    });

    /// <summary>TM_CS_TAKE_ITEM: taker @7, item @11.</summary>
    public static byte[] TakeFrame(uint taker, uint item) => Pair(Take, taker, item);

    /// <summary>TM_CS_ERASE_ITEM: count u8 @7, then 12-byte records (item, count i64).</summary>
    public static byte[] EraseFrame(IReadOnlyList<(uint Item, long Count)> items) => Build(Erase, 1 + items.Count * 12, p =>
    {
        p[0] = (byte)items.Count;
        for (var i = 0; i < items.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(p[(1 + i * 12)..], items[i].Item);
            BinaryPrimitives.WriteInt64LittleEndian(p[(5 + i * 12)..], items[i].Count);
        }
    });

    /// <summary>TM_CS_CHANGE_ITEM_POSITION: is_storage @7, the two items @8 and @12.</summary>
    public static byte[] MoveItemFrame(uint first, uint second) => Build(MoveItem, 9, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p[1..], first);
        BinaryPrimitives.WriteUInt32LittleEndian(p[5..], second);
    });

    /// <summary>TM_CS_ARRANGE_ITEM: is_storage @7.</summary>
    public static byte[] SortBagFrame() => Build(SortBag, 1);

    public static byte[] EmotionFrame(int emotion) =>
        Build(Emotion, 4, p => BinaryPrimitives.WriteInt32LittleEndian(p, emotion));

    public static byte[] TargetFrame(uint target) =>
        Build(Target, 4, p => BinaryPrimitives.WriteUInt32LittleEndian(p, target));

    public static byte[] ContactFrame(uint npc) =>
        Build(Contact, 4, p => BinaryPrimitives.WriteUInt32LittleEndian(p, npc));

    /// <summary>TM_CS_GET_REGION_INFO: x @7, y @11.</summary>
    public static byte[] RegionInfoFrame(float x, float y) => Build(RegionInfo, 8, p =>
    {
        BinaryPrimitives.WriteSingleLittleEndian(p, x);
        BinaryPrimitives.WriteSingleLittleEndian(p[4..], y);
    });

    /// <summary>TM_CS_REGION_UPDATE: tick @7, x/y/z @11/15/19, stopped @23.</summary>
    public static byte[] RegionUpdateFrame(uint tick, float x, float y, bool stopped) => Build(RegionUpdate, 17, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p, tick);
        BinaryPrimitives.WriteSingleLittleEndian(p[4..], x);
        BinaryPrimitives.WriteSingleLittleEndian(p[8..], y);
        p[16] = stopped ? (byte)1 : (byte)0;
    });

    /// <summary>TM_TRADE: partner @7, mode @11, item @12, code @16, uid @20, count @28, up to 97 bytes.</summary>
    public static byte[] TradeFrame(uint partner, byte mode, ItemRecord? item = null, long count = 0) => Build(Trade, 90, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p, partner);
        p[4] = mode;
        if (item is { } offered)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(p[5..], offered.Handle);
            BinaryPrimitives.WriteInt32LittleEndian(p[9..], offered.Code);
            BinaryPrimitives.WriteInt64LittleEndian(p[13..], offered.Uid);
        }

        BinaryPrimitives.WriteInt64LittleEndian(p[21..], count);
    });

    /// <summary>A chat line to one player: target[21] @7.</summary>
    public static byte[] WhisperFrame(string to, string message)
    {
        var frame = ChatFrame(message, WhisperChatType);
        Ascii(frame.AsSpan(HeaderSize, 21), to);
        return frame;
    }

    private static byte[] Pair(ushort id, uint first, uint second) => Build(id, 8, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p, first);
        BinaryPrimitives.WriteUInt32LittleEndian(p[4..], second);
    });

    // ---- received ----

    public static short I16(byte[] f, int offset) => BinaryPrimitives.ReadInt16LittleEndian(f.AsSpan(offset));
    public static ushort U16(byte[] f, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(offset));
    public static long I64(byte[] f, int offset) => BinaryPrimitives.ReadInt64LittleEndian(f.AsSpan(offset));

    /// <summary>TM_SC_INVENTORY: count u16 @7, 85-byte records from @9.</summary>
    public static IEnumerable<ItemRecord> ItemsOf(byte[] f)
    {
        const int size = 85;
        var count = U16(f, 7);
        for (var at = 9; count-- > 0 && at + size <= f.Length; at += size)
            yield return new ItemRecord(U32(f, at), I32(f, at + 4), I64(f, at + 8), I64(f, at + 16), I16(f, at + 75), I32(f, at + 81));
    }

    /// <summary>TM_SC_ERASE_ITEM: count u8 @7, then the item and the amount erased.</summary>
    public static IEnumerable<(uint Handle, long Count)> ErasedOf(byte[] f)
    {
        for (var i = 0; i < f[7] && 8 + (i + 1) * 12 <= f.Length; i++)
            yield return (U32(f, 8 + i * 12), I64(f, 12 + i * 12));
    }

    /// <summary>TM_SC_SKILL_LIST: owner @7, count @11, 14-byte records from @14 (id, base level, level, cooldowns in ticks).</summary>
    public static IEnumerable<(int Skill, byte Level, uint RemainingTicks)> SkillsOf(byte[] f)
    {
        var count = U16(f, 11);
        for (var at = 14; count-- > 0 && at + 14 <= f.Length; at += 14)
            yield return (I32(f, at), f[at + 5], U32(f, at + 10));
    }

    /// <summary>TM_SC_SKILL: skill u16 @7, caster @10, stage @31, caster mp @44; error @52 or, on a fire, 45-byte hits from @57.</summary>
    public static SkillEvent SkillEventOf(byte[] f)
    {
        var stage = f[31];
        var hits = Array.Empty<(byte, uint, int)>();
        if (stage is Fire or RegionFire && f.Length >= 57)
        {
            hits = new (byte, uint, int)[Math.Min(U16(f, 55), (f.Length - 57) / 45)];
            for (var i = 0; i < hits.Length; i++)
                hits[i] = (f[57 + i * 45], U32(f, 58 + i * 45), I32(f, 62 + i * 45));
        }

        return new SkillEvent(U16(f, 7), U32(f, 10), stage, I32(f, 44), stage is Fire or RegionFire ? (ushort)0 : U16(f, 52), hits);
    }
}
